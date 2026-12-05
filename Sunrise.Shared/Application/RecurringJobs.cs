using System.Formats.Tar;
using System.IO.Compression;
using CSharpFunctionalExtensions;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MySql.Data.MySqlClient;
using Serilog;
using Sunrise.Shared.Database;
using Sunrise.Shared.Database.Models.Users;
using Sunrise.Shared.Database.Objects;
using Sunrise.Shared.Enums;
using Sunrise.Shared.Enums.Leaderboards;
using Sunrise.Shared.Enums.Users;
using Sunrise.Shared.Repositories;
using Sunrise.Shared.Repositories.Multiplayer;
using Sunrise.Shared.Services;
using GameMode = Sunrise.Shared.Enums.Beatmaps.GameMode;

namespace Sunrise.Shared.Application;

public class RecurringJobs
{
    private static readonly TimeSpan DatabaseBackupTimeout = TimeSpan.FromHours(1);

    public static void Initialize(IRecurringJobManager recurringJobManager)
    {
        recurringJobManager.AddOrUpdate("Backup database", () => BackupDatabase(CancellationToken.None), "0 3 * * *"); // At 03:00 UTC

        recurringJobManager.AddOrUpdate("Save users stats snapshots", () => SaveUsersStatsSnapshots(CancellationToken.None), "59 23 * * *"); // At 23:59 UTC

        // TODO: Disabling inactive users wasn't fully thought through. I would keep it as deprecated for now and maybe revisit it in the future.
        // recurringJobManager.AddOrUpdate("Disable inactive users", () => DisableInactiveUsers(CancellationToken.None), "0 1 * * *"); // At 01:00 UTC

        recurringJobManager.AddOrUpdate("Refresh users hypes", () => RefreshUsersHypes(CancellationToken.None), "0 0 * * 1"); // At 00:00 UTC on Monday

        recurringJobManager.AddOrUpdate("Refresh server bot account", () => RefreshServerBotAccount(CancellationToken.None), "*/1 * * * *"); // Every minute

        recurringJobManager.AddOrUpdate<SessionRepository>("ClearInactiveSessions", sessions => sessions.ClearInactiveSessions(), "*/1 * * * *"); // Every minute

        recurringJobManager.AddOrUpdate<MatchRepository>("ClearInactiveMatches", matches => matches.ClearInactiveMatches(), Cron.Minutely);

        recurringJobManager.AddOrUpdate("Fetch database metrics", () => SunriseMetrics.RefreshDatabaseMetricsAsync(), "*/1 * * * *");
    }

    public static async Task RefreshServerBotAccount(CancellationToken ct)
    {
        using var scope = ServicesProviderHolder.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<DatabaseService>();

        var botUser = await database.Users.GetServerBot();
        if (botUser == null)
            return;

        Configuration.BotUsername = botUser.Username;
    }

    public static async Task SaveUsersStatsSnapshots(CancellationToken ct)
    {
        using var scope = ServicesProviderHolder.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<DatabaseService>();

        var pageSize = 1000;

        foreach (var i in Enum.GetValues<GameMode>())
        {
            for (var x = 1; ; x++)
            {
                var usersStats = await database.Users.Stats.GetUsersStats(i,
                    LeaderboardSortType.Pp,
                    options: new QueryOptions(true, new Pagination(x, pageSize))
                    {
                        QueryModifier = q => q.Cast<UserStats>()
                            .Where(us => us.PerformancePoints > 0) // TODO: Check later how it affects the database growth for pp == 0 and give additional review when we are going to revisit disabling inactive users. 
                            .Include(us => us.User)
                    },
                    ct: ct);

                var usersSnapshots = await database.Users.Stats.Snapshots.GetUsersAllStatsSnapshot(usersStats.Select(us => us.UserId).ToList(), i, ct);
                var (usersGlobalRanks, usersCountryRanks) = await database.Users.Stats.Ranks.GetUsersRanks(usersStats.Select(us => us.User).ToList(), i, ct);

                Parallel.ForEach(
                    usersSnapshots,
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = Environment.ProcessorCount
                    },
                    (currentSnapshot, _) =>
                    {
                        var rankSnapshots = currentSnapshot.Value.GetSnapshots();

                        rankSnapshots.Sort((a, b) => a.SavedAt.CompareTo(b.SavedAt));

                        if (rankSnapshots.Count >= 70) rankSnapshots = rankSnapshots[1..]; // Remove the oldest snapshot

                        var (globalRank, countryRank) = (usersGlobalRanks[currentSnapshot.Key], usersCountryRanks[currentSnapshot.Key]);
                        var stats = usersStats.First(us => us.UserId == currentSnapshot.Key);

                        rankSnapshots.Add(new StatsSnapshot
                        {
                            Rank = globalRank,
                            CountryRank = countryRank,
                            PerformancePoints = stats.PerformancePoints
                        });

                        currentSnapshot.Value.SetSnapshots(rankSnapshots);
                    });

                await database.Users.Stats.Snapshots.UpdateUserStatsSnapshot(usersSnapshots.Values.ToList());

                if (usersStats.Count < pageSize) break;
            }
        }
    }

    public static async Task DisableInactiveUsers(CancellationToken ct)
    {
        using var scope = ServicesProviderHolder.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<DatabaseService>();

        var pageSize = 50;

        for (var i = 1; ; i++)
        {
            var users = await database.Users.GetValidUsers(options: new QueryOptions(new Pagination(i, pageSize)), ct: ct);

            foreach (var user in users.Where(user => user.LastOnlineTime.AddDays(90) < DateTime.UtcNow))
            {
                ct.ThrowIfCancellationRequested();
                await database.Users.Moderation.DisableUser(user.Id);
            }

            if (users.Count < pageSize) break;
        }

    }

    public static async Task RefreshUsersHypes(CancellationToken ct)
    {
        using var scope = ServicesProviderHolder.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<DatabaseService>();

        var pageSize = 50;

        for (var i = 1; ; i++)
        {
            var users = await database.Users.GetUsers(options: new QueryOptions(new Pagination(i, pageSize))
            {
                QueryModifier = q => q.Cast<User>().Include(x => x.Inventory.Where(y => y.ItemType == ItemType.Hype))
            },
                ct: ct);

            foreach (var user in users.Where(user =>
                     {
                         var userHypes = user.Inventory.FirstOrDefault(x => x.ItemType == ItemType.Hype);

                         return userHypes == null || userHypes.Quantity < Configuration.UserHypesWeekly;
                     }))
            {
                ct.ThrowIfCancellationRequested();
                await database.Users.Inventory.SetInventoryItem(user, ItemType.Hype, Configuration.UserHypesWeekly);
            }

            if (users.Count < pageSize) break;
        }

    }

    public static async Task RecalculateDisabledUsersStats(CancellationToken ct)
    {
        const int pageSize = 50;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            using var scope = ServicesProviderHolder.CreateScope();
            var database = scope.ServiceProvider.GetRequiredService<DatabaseService>();
            var calculatorService = scope.ServiceProvider.GetRequiredService<CalculatorService>();

            var brokenStats = await database.DbContext.UserStats
                .Include(us => us.User)
                .Where(us => us.User.AccountStatus == UserAccountStatus.Disabled)
                .Where(us => us.PerformancePoints == -1 || us.Accuracy == -1)
                .OrderBy(us => us.Id)
                .Take(pageSize)
                .ToListAsync(ct);

            if (brokenStats.Count == 0)
                break;

            foreach (var stats in brokenStats)
            {
                ct.ThrowIfCancellationRequested();

                var user = stats.User;

                var pp = await calculatorService.CalculateUserWeightedPerformance(user, stats.GameMode);
                var acc = await calculatorService.CalculateUserWeightedAccuracy(user, stats.GameMode);

                stats.PerformancePoints = pp;
                stats.Accuracy = acc;

                await database.Users.Stats.UpdateUserStats(stats, user);

                Log.Information(
                    "Recalculated disabled user {UserId} stats for {GameMode}: PP {OldPp} -> {NewPp}, Acc -> {NewAcc}",
                    user.Id,
                    stats.GameMode,
                    -1,
                    pp,
                    acc);
            }
        }

        Log.Information("Finished recalculating disabled users stats");
    }

    [AutomaticRetry(Attempts = 0)]
    public static async Task BackupDatabase(CancellationToken ct)
    {
        var dataFolderPath = Path.Combine(Configuration.DataPath, "Files");
        var backupPath = Path.Combine(Configuration.DataPath, "Backups");

        const string databaseBackupString = "backup_mysql_{0}_{1}.sql";
        string? backupDatabaseFilePath = null;

        var databaseBackupFilePath = Path.Combine(Configuration.DataPath, databaseBackupString);

        var archiveFileName = Path.Combine(backupPath, $"Backup_{DateTime.UtcNow:yyyyMMddHHmmss}.tar.gz");

        try
        {
            if (!Directory.Exists(backupPath)) Directory.CreateDirectory(backupPath);

            var files = Directory.GetFiles(backupPath);

            if (Configuration.MaxDailyBackupCount == 0)
                return;

            if (files.Length >= Configuration.MaxDailyBackupCount)
            {
                var oldestFile = files.OrderBy(f => new FileInfo(f).CreationTime).First();
                File.Delete(oldestFile);
            }
            
            var backupDatabaseResult = await CreateDatabaseBackup(databaseBackupFilePath, ct);

            if (backupDatabaseResult.IsFailure)
                throw new Exception(backupDatabaseResult.Error);

            backupDatabaseFilePath = backupDatabaseResult.Value;
            var backupDatabaseFilename = Path.GetFileName(backupDatabaseFilePath);

            await using var archiveStream = File.OpenWrite(archiveFileName);
            await using var gzipStream = new GZipStream(archiveStream, CompressionLevel.Fastest);
            await using var tarWriter = new TarWriter(gzipStream, TarEntryFormat.Gnu, false);
            
            await AddFileToTar(tarWriter, backupDatabaseFilePath, backupDatabaseFilename, ct);

            foreach (var filePath in GetFilesRecursively(dataFolderPath, ct))
            {
                ct.ThrowIfCancellationRequested();

                var relativePath = Path.GetRelativePath(Configuration.DataPath, filePath).Replace('\\', '/');
                await AddFileToTar(tarWriter, filePath, relativePath, ct);
            }
        }
        catch (Exception)
        {
            if (File.Exists(archiveFileName))
                File.Delete(archiveFileName);

            throw;
        }
        finally
        {
            if (backupDatabaseFilePath != null && File.Exists(backupDatabaseFilePath))
                File.Delete(backupDatabaseFilePath);
        }
    }

    private static async Task AddFileToTar(TarWriter tarWriter, string filePath, string entryName, CancellationToken ct = default)
    {
        await using var fileStream = File.OpenRead(filePath);

        var entry = new GnuTarEntry(TarEntryType.RegularFile, entryName)
        {
            DataStream = fileStream
        };

        await tarWriter.WriteEntryAsync(entry, ct);
    }

    private static async Task<Result<string>> CreateDatabaseBackup(string databaseBackupFilePathString, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(DatabaseBackupTimeout);

        await using var conn = new MySqlConnection(Configuration.DatabaseConnectionString);
        await using var cmd = new MySqlCommand { Connection = conn };
        using var mb = new MySqlBackup(cmd);

        var databaseBackupFilename = string.Format(databaseBackupFilePathString, mb.Database.Name, DateTime.UtcNow.ToString("yyyyMMddHHmmss"));

        try
        {
            await conn.OpenAsync(timeoutCts.Token);

            await using (timeoutCts.Token.Register(mb.StopAllProcess))
            {
                await Task.Run(() => mb.ExportToFile(databaseBackupFilename));
            }

            timeoutCts.Token.ThrowIfCancellationRequested();

            return databaseBackupFilename;
        }
        catch (Exception ex)
        {
            if (File.Exists(databaseBackupFilename))
                File.Delete(databaseBackupFilename);

            return Result.Failure<string>(timeoutCts.IsCancellationRequested ? "Database backup operation timed out" : ex.Message);
        }
    }

    private static IEnumerable<string> GetFilesRecursively(string directory, CancellationToken ct = default)
    {
        foreach (var filePath in Directory.EnumerateFiles(directory))
        {
            ct.ThrowIfCancellationRequested();
            yield return filePath;
        }

        foreach (var subDirectory in Directory.EnumerateDirectories(directory))
        {
            ct.ThrowIfCancellationRequested();

            foreach (var filePath in GetFilesRecursively(subDirectory, ct))
            {
                yield return filePath;
            }
        }
    }
}