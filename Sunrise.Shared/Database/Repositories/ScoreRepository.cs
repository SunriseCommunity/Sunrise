using Sunrise.Shared.Database.Models.Beatmap;
using EFCoreSecondLevelCacheInterceptor;
using System.Data;
using CSharpFunctionalExtensions;
using EntityFrameworkCore.Locking;
using Microsoft.EntityFrameworkCore;
using osu.Shared;
using Sunrise.Shared.Application;
using Sunrise.Shared.Database.Extensions;
using Sunrise.Shared.Database.Models;
using Sunrise.Shared.Database.Models.Users;
using Sunrise.Shared.Database.Objects;
using Sunrise.Shared.Database.Services;
using Sunrise.Shared.Database.Services.Users;
using Sunrise.Shared.Enums.Beatmaps;
using Sunrise.Shared.Enums.Leaderboards;
using Sunrise.Shared.Enums.Scores;
using Sunrise.Shared.Enums.Users;
using Sunrise.Shared.Extensions.Beatmaps;
using Sunrise.Shared.Extensions.Scores;
using Sunrise.Shared.Objects;
using Sunrise.Shared.Utils;
using GameMode = Sunrise.Shared.Enums.Beatmaps.GameMode;
using SubmissionStatus = Sunrise.Shared.Enums.Scores.SubmissionStatus;

namespace Sunrise.Shared.Database.Repositories;

public class ScoreRepository(SunriseDbContext dbContext, ScoreFileService scoreFileService, UserRelationshipService userRelationshipService)
{

    public ScoreFileService Files { get; } = scoreFileService;

    public async Task<Result> AddScore(Score score)
    {
        return await ResultUtil.TryExecuteAsync(async () =>
        {
            var beatmapHashStatus = await dbContext.BeatmapHashStatuses.NotCacheable().FirstOrDefaultAsync(h => h.BeatmapHash == score.BeatmapHash)
                             ?? dbContext.BeatmapHashStatuses.Add(new BeatmapHashStatus
                             {
                                 BeatmapHash = score.BeatmapHash,
                                 BeatmapId = score.BeatmapId,
                                 CheckedAt = DateTime.UtcNow
                             }).Entity;

            if (score.BeatmapHashStatus != null)
                beatmapHashStatus.Status = score.BeatmapHashStatus.Status;

            score.BeatmapHashStatus = beatmapHashStatus;
            dbContext.Scores.Add(score);
            await dbContext.SaveChangesAsync();
        });
    }

    public async Task<Result> UpdateScore(Score score)
    {
        return await ResultUtil.TryExecuteAsync(async () =>
        {
            dbContext.UpdateEntity(score);
            await dbContext.SaveChangesAsync();
        });
    }

    public async Task<(List<Score>, int)> GetBestScoresByGameMode(GameMode mode, QueryOptions? options = null, CancellationToken ct = default,
        BeatmapStatus[]? allowedStatuses = null, int? afterId = null)
    {
        var candidates = BuildVisibleScoresQuery(allowedStatuses ?? BeatmapStatusExtensions.RankedStatuses)
            .Where(s => s.IsPassed && s.SubmissionStatus != SubmissionStatus.Failed && s.GameMode == EF.Constant(mode));

        if (!Configuration.UseNewPerformanceCalculationAlgorithm)
            candidates = candidates.Where(s => s.SubmissionStatus == SubmissionStatus.Best);

        var totalCount = options?.IgnoreCountQueryIfExists == true ? -1 : await candidates
            .GroupBy(s => new { s.UserId, s.BeatmapId })
            .CountAsync(ct);

        var candidateSql = candidates.Select(s => new { s.Id, s.UserId, s.BeatmapId, s.PerformancePoints, s.TotalScore, s.WhenPlayed }).ToQueryString();
        var rankingColumn = Configuration.UseNewPerformanceCalculationAlgorithm || GameModeExtensions.GetGameModesWithoutScoreMultiplier().Contains(mode)
            ? nameof(Score.PerformancePoints)
            : nameof(Score.TotalScore);

        // Rank only IDs and ordering columns; load full score records after choosing winners.
        var winners = dbContext.Scores
            .FromSqlRaw($"""
                        SELECT s.* FROM score AS s
                        INNER JOIN (
                            SELECT ranked.Id FROM (
                                SELECT c.Id, ROW_NUMBER() OVER (
                                    PARTITION BY c.UserId, c.BeatmapId
                                    ORDER BY c.`{rankingColumn}` DESC, c.WhenPlayed, c.Id
                                ) AS ScoreRank
                                FROM ({candidateSql}) AS c
                            ) AS ranked
                            WHERE ranked.ScoreRank = 1
                        ) AS winners ON winners.Id = s.Id
                        """);

        var scoresQuery = afterId != null
            ? winners.Where(x => x.Id > afterId).OrderBy(x => x.Id)
            : winners
                .OrderByDescending(x => x.PerformancePoints)
                .ThenBy(x => x.WhenPlayed)
                .ThenBy(x => x.Id);

        var scores = await scoresQuery.UseQueryOptions(options).ToListAsync(cancellationToken: ct);

        return (scores, totalCount);
    }

    public async Task<Score?> GetScore(int id, QueryOptions? options = null, bool? filterValidScores = true, CancellationToken ct = default)
    {
        var baseScores = dbContext.Scores.AsQueryable();

        if (filterValidScores.HasValue && filterValidScores.Value)
        {
            baseScores = baseScores.FilterValidScores();
        }

        return await baseScores
            .Where(s => s.Id == id)
            .UseQueryOptions(options)
            .FirstOrDefaultAsync(cancellationToken: ct);
    }

    public async Task<Score?> GetScore(string scoreHash, QueryOptions? options = null, CancellationToken ct = default)
    {
        return await dbContext.Scores
            .FilterValidScores()
            .Where(s => s.ScoreHash == scoreHash)
            .UseQueryOptions(options)
            .FirstOrDefaultAsync(cancellationToken: ct);
    }

    public async Task<(List<KeyValuePair<int, int>>, int)> GetUserMostPlayedBeatmapIds(int userId, GameMode mode, QueryOptions? options = null, CancellationToken ct = default)
    {
        var groupedBeatmapsQuery = dbContext.Scores
            .FilterValidScores()
            .Where(s => s.UserId == userId && s.GameMode == mode)
            .GroupScoresByBeatmapPlaycount();

        var groupedBeatmapsCount = options?.IgnoreCountQueryIfExists == true ? -1 : await groupedBeatmapsQuery.CountAsync(cancellationToken: ct);

        var mostPlayedBeatmaps = await groupedBeatmapsQuery
            .OrderByDescending(g => g.Count)
            .ThenByDescending(g => g.WhenPlayed)
            .UseQueryOptions(options)
            .Select(g => new KeyValuePair<int, int>(g.Key, g.Count))
            .ToListAsync(cancellationToken: ct);

        return (mostPlayedBeatmaps, groupedBeatmapsCount);
    }

    public async Task<Score?> GetUserLastScore(int userId, QueryOptions? options = null, CancellationToken ct = default)
    {
        return await dbContext.Scores
            .FilterValidScores()
            .Where(s => s.UserId == userId)
            .OrderByDescending(s => s.WhenPlayed)
            .UseQueryOptions(options)
            .FirstOrDefaultAsync(cancellationToken: ct);
    }

    public async Task<(List<Score> Scores, int TotalCount)> GetBeatmapScores(string beatmapHash, GameMode gameMode,
        LeaderboardType type = LeaderboardType.Global, Mods? mods = null, User? user = null, QueryOptions? options = null, CancellationToken ct = default)
    {
        var scoresGrouped = dbContext.Scores
            .FilterValidScores()
            .FilterPassedScoreableScores()
            .Where(s =>
                s.BeatmapHash == EF.Constant(beatmapHash) &&
                s.GameMode == EF.Constant(gameMode));

        if (type is LeaderboardType.GlobalWithMods && mods != null)
        {
            scoresGrouped = scoresGrouped.Where(s => s.Mods == EF.Constant(mods));
        }

        if (type is LeaderboardType.GlobalIncludesMods && mods != null)
        {
            scoresGrouped = mods != Mods.None ? scoresGrouped.Where(s => (s.Mods & EF.Constant(mods)) == EF.Constant(mods)) : scoresGrouped.Where(s => s.Mods == EF.Constant(Mods.None));
        }

        if (type is LeaderboardType.Country && user != null) scoresGrouped = scoresGrouped.Where(s => s.User!.Country == EF.Constant(user.Country));

        if (type is LeaderboardType.Friends && user != null)
        {
            var (friends, _) = await userRelationshipService.GetUserFriends(user.Id,
                new QueryOptions
                {
                    IgnoreCountQueryIfExists = true
                },
                ct);

            var friendIds = friends.Select(f => f.Id).ToHashSet();

            scoresGrouped = scoresGrouped.Where(s => friendIds.Contains(s.UserId));
        }

        var totalCount = options?.IgnoreCountQueryIfExists == true ? -1 : await scoresGrouped
            .Where(s => s.SubmissionStatus == SubmissionStatus.Best)
            .GroupBy(s => new { s.UserId, s.BeatmapId })
            .CountAsync(ct);

        var scoresQuery = dbContext.Scores.FromSqlRaw(scoresGrouped.SelectUsersPersonalBestScores().ToQueryString());
        var scores = await scoresQuery
            .OrderByScoreValueDescending()
            .UseQueryOptions(options)
            .ToListAsync(cancellationToken: ct);

        return (scores, totalCount);
    }

    public async Task<(List<Score> Scores, int TotalCount)> GetUserScores(int userId, GameMode mode, ScoreTableType type, QueryOptions? options = null, CancellationToken ct = default)
    {
        var scoresQuery = dbContext.Scores
            .FilterValidScores()
            .Where(s => s.GameMode == EF.Constant(mode));

        // Top must still select each beatmap's winner across all users.
        if (type != ScoreTableType.Top)
            scoresQuery = scoresQuery.Where(s => s.UserId == EF.Constant(userId));

        var totalCount = -1;
        switch (type)
        {
            case ScoreTableType.Best:
                scoresQuery = scoresQuery.FilterPassedRankedScores();
                if (options?.IgnoreCountQueryIfExists != true)
                    totalCount = await scoresQuery
                        .Where(s => Configuration.UseNewPerformanceCalculationAlgorithm || s.SubmissionStatus == SubmissionStatus.Best)
                        .GroupBy(s => s.BeatmapId).CountAsync(ct);
                scoresQuery = scoresQuery
                    .SelectUsersPersonalBestScores(Configuration.UseNewPerformanceCalculationAlgorithm);
                break;
            case ScoreTableType.Top:
                var userBeatmapIds = scoresQuery.Where(s => s.UserId == EF.Constant(userId) && s.SubmissionStatus == SubmissionStatus.Best)
                    .Select(s => s.BeatmapId);
                scoresQuery = scoresQuery
                    .Where(s => userBeatmapIds.Contains(s.BeatmapId))
                    .FilterPassedScoreableScores()
                    .SelectBeatmapsBestScores();
                break;
            case ScoreTableType.Recent:
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(type), type, null);
        }

        switch (type)
        {
            case ScoreTableType.Best:
                scoresQuery = dbContext.Scores.FromSqlRaw(scoresQuery.ToQueryString())
                    .OrderByDescending(s => s.PerformancePoints)
                    .ThenBy(s => s.WhenPlayed)
                    .ThenBy(s => s.Id);
                break;
            case ScoreTableType.Top:
                scoresQuery = dbContext.Scores.FromSqlRaw(scoresQuery.ToQueryString())
                    .OrderByDescending(s => s.WhenPlayed);
                break;
            case ScoreTableType.Recent:
                scoresQuery = scoresQuery
                    .OrderByDescending(s => s.WhenPlayed);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(type), type, null);
        }

        if (type == ScoreTableType.Top)
            scoresQuery = scoresQuery.Where(s => s.UserId == userId);

        if (type != ScoreTableType.Best && options?.IgnoreCountQueryIfExists != true)
            totalCount = await scoresQuery.CountAsync(ct);

        var scores = await scoresQuery
            .UseQueryOptions(options)
            .ToListAsync(cancellationToken: ct);

        return (scores, totalCount);
    }

    public async Task<Dictionary<DateTime, int>> GetUserPlayHistoryScores(int userId, CancellationToken ct = default)
    {
        return await dbContext.Scores
            .FilterValidScores()
            .Where(s => s.UserId == userId)
            .GroupBy(s => new
            {
                s.WhenPlayed.Year,
                s.WhenPlayed.Month
            })
            .Select(g => new
            {
                Date = new DateTime(g.Key.Year, g.Key.Month, 1, 0, 0, 0, DateTimeKind.Utc),
                Count = g.Count()
            })
            .ToDictionaryAsync(x => x.Date, x => x.Count, ct);
    }

    public async Task<(List<Score>, int)> GetScores(
        GameMode? mode = null,
        QueryOptions? options = null,
        int? startFromId = null,
        int? userId = null,
        Mods? mods = null,
        SubmissionStatus? submissionStatus = null,
        BeatmapStatus? beatmapStatus = null,
        DateTime? submittedFrom = null,
        DateTime? submittedTo = null,
        ScoreSortType? sort = null,
        bool filterValidScores = true,
        CancellationToken ct = default)
    {
        var scoresQuery = BuildScoresQuery(mode,
            startFromId,
            userId,
            mods,
            submissionStatus,
            beatmapStatus,
            submittedFrom,
            submittedTo,
            filterValidScores);

        scoresQuery = sort switch
        {
            ScoreSortType.Performance => scoresQuery.OrderByDescending(s => s.PerformancePoints).ThenBy(s => s.WhenPlayed).ThenBy(s => s.Id),
            ScoreSortType.Date => scoresQuery.OrderByDescending(s => s.WhenPlayed),
            _ => scoresQuery
        };

        var totalCount = options?.IgnoreCountQueryIfExists == true ? -1 : await scoresQuery.CountAsync(cancellationToken: ct);

        var scores = await scoresQuery
            .UseQueryOptions(options)
            .ToListAsync(cancellationToken: ct);

        return (scores, totalCount);
    }

    public async Task<List<int>> GetScoreIdsForBulkProcessing(
        GameMode? mode = null,
        int? userId = null,
        Mods? mods = null,
        SubmissionStatus? submissionStatus = null,
        BeatmapStatus? beatmapStatus = null,
        DateTime? submittedFrom = null,
        DateTime? submittedTo = null,
        int? startFromId = null,
        int limit = 500,
        bool filterValidScores = false,
        CancellationToken ct = default)
    {
        var scoresQuery = BuildScoresQuery(mode,
            startFromId,
            userId,
            mods,
            submissionStatus,
            beatmapStatus,
            submittedFrom,
            submittedTo,
            filterValidScores);

        return await scoresQuery
            .OrderBy(s => s.Id)
            .Select(s => s.Id)
            .Take(limit)
            .ToListAsync(ct);
    }

    private IQueryable<Score> BuildScoresQuery(
        GameMode? mode,
        int? startFromId,
        int? userId,
        Mods? mods,
        SubmissionStatus? submissionStatus,
        BeatmapStatus? beatmapStatus,
        DateTime? submittedFrom,
        DateTime? submittedTo,
        bool filterValidScores)
    {
        var scoresQuery = filterValidScores ? dbContext.Scores.FilterValidScores() : dbContext.Scores.AsQueryable();

        if (mode != null) scoresQuery = scoresQuery.Where(s => s.GameMode == mode);
        if (startFromId != null) scoresQuery = scoresQuery.Where(s => s.Id >= startFromId);
        if (userId != null) scoresQuery = scoresQuery.Where(s => s.UserId == userId);
        if (submissionStatus != null) scoresQuery = scoresQuery.Where(s => s.SubmissionStatus == submissionStatus);
        if (beatmapStatus != null) scoresQuery = scoresQuery.Where(s => s.BeatmapHashStatus!.Status == beatmapStatus);
        if (submittedFrom != null) scoresQuery = scoresQuery.Where(s => s.WhenPlayed >= submittedFrom);
        if (submittedTo != null) scoresQuery = scoresQuery.Where(s => s.WhenPlayed <= submittedTo);
        if (mods != null) scoresQuery = scoresQuery.Where(s => s.Mods == EF.Constant(mods.Value));

        return scoresQuery;
    }

    public async Task<List<(Score Score, int? LeaderboardPosition)>> GetScoresWithLeaderboardPositions(List<Score> scores, CancellationToken ct = default)
    {
        if (scores.Count == 0) return [];

        var scoresIds = string.Join(",", scores.Select(s => s.Id));

        var connection = dbContext.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
            await connection.OpenAsync(ct);

        var gameModesWithoutScoreMultiplier = GameModeExtensions.GetGameModesWithoutScoreMultiplier();

        var orderByValue = gameModesWithoutScoreMultiplier.Contains(scores.FirstOrDefault()?.GameMode ?? GameMode.Standard) ? nameof(Score.PerformancePoints) : nameof(Score.TotalScore);

        await using var command = connection.CreateCommand();
        command.CommandText = $"""

                                       SELECT Id,
                                              RANK() OVER (PARTITION BY BeatmapId ORDER BY {orderByValue} DESC) AS LeaderboardPosition
                                       FROM score
                                       WHERE Id IN ({scoresIds})
                               """;

        var leaderboardMap = new Dictionary<long, int>();

        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var id = reader.GetInt64(0);
                var rank = reader.GetInt32(1);
                leaderboardMap[id] = rank;
            }
        }

        return scores.Select(score => (score, leaderboardMap.TryGetValue(score.Id, out var position) ? (int?)position : null)).ToList();
    }

    public async Task<long> CountScores(CancellationToken ct = default)
    {
        return await BuildVisibleScoresQuery().LongCountAsync(cancellationToken: ct);
    }

    public async Task<Dictionary<GameMode, long>> CountScoresByGameMode(CancellationToken ct = default)
    {
        return await BuildVisibleScoresQuery()
            .GroupBy(s => s.GameMode)
            .Select(g => new
            {
                GameMode = g.Key,
                Count = g.LongCount()
            })
            .ToDictionaryAsync(k => k.GameMode, v => v.Count, ct);
    }

    private IQueryable<Score> BuildVisibleScoresQuery(BeatmapStatus[]? allowedStatuses = null)
    {
        var restrictedUsers = dbContext.Users.Where(u => u.AccountStatus == UserAccountStatus.Restricted).Select(u => u.Id);
        var invalidBeatmaps = allowedStatuses != null
            ? dbContext.BeatmapHashStatuses.Where(b => !EF.Constant(allowedStatuses).Contains(b.Status))
            : dbContext.BeatmapHashStatuses.Where(b => b.Status == BeatmapStatus.Unknown);
        var invalidHashes = invalidBeatmaps.Select(b => b.BeatmapHash);

        // Foreign keys guarantee both targets exist; exclusions avoid joining them for every score.
        return dbContext.Scores.Where(s => s.SubmissionStatus != SubmissionStatus.Deleted
                                           && s.SubmissionStatus != SubmissionStatus.Unknown
                                           && !restrictedUsers.Contains(s.UserId)
                                           && !invalidHashes.Contains(s.BeatmapHash));
    }

    public async Task<(Score? Score, UserBeatmapPeers Peers)> GetUserScoreByIdWithBeatmapPeersForUpdate(
        int userId,
        string beatmapHash,
        GameMode gameMode,
        Mods mods,
        int? scoreId = null,
        CancellationToken ct = default)
    {
        var validPeersQuery = dbContext.Scores
            .AsNoTracking()
            .Where(s =>
                s.UserId == userId
                && s.BeatmapHash == beatmapHash
                && s.GameMode == gameMode)
            .FilterValidScores()
            .FilterPassedScoreableScores();

        if (scoreId.HasValue)
            validPeersQuery = validPeersQuery.Where(s => s.Id != scoreId.Value);

        var validPeers = await validPeersQuery.ToListAsync(ct);

        var idsToLock = GetUserPersonalBestScoreIds(validPeers, userId, mods);
        if (scoreId.HasValue)
            idsToLock.Add(scoreId.Value);

        if (idsToLock.Count == 0)
            return (null, new UserBeatmapPeers(null, null));

        var lockedScores = await dbContext.Scores
            .IgnoreAutoIncludes()
            .Where(s => idsToLock.Contains(s.Id))
            .OrderBy(s => s.Id)
            .ForUpdate()
            .ToListAsync(ct);

        var targetScore = scoreId.HasValue ? lockedScores.SingleOrDefault(s => s.Id == scoreId.Value) : null;
        var lockedPeers = lockedScores.Where(s => s.Id != scoreId).ToList();

        var peers = new UserBeatmapPeers(
            lockedPeers.Where(s => s.Mods == mods).ToList().GetUserPersonalBestScores(userId),
            lockedPeers.GetUserPersonalBestScores(userId));

        return (targetScore, peers);
    }

    private static List<int> GetUserPersonalBestScoreIds(List<Score> peers, int userId, Mods mods)
    {
        var sameModsBest = peers.Where(s => s.Mods == mods).ToList().GetUserPersonalBestScores(userId);
        var overallBest = peers.GetUserPersonalBestScores(userId);

        return new List<Score?>
            {
                sameModsBest?.BestScoreByScoreValue,
                sameModsBest?.BestScoreForPerformanceCalculation,
                overallBest?.BestScoreByScoreValue,
                overallBest?.BestScoreForPerformanceCalculation
            }
            .Where(s => s != null)
            .Select(s => s!.Id)
            .Distinct()
            .ToList();
    }

    public async Task<int?> GetUserMaxComboExcluding(
        int userId,
        GameMode gameMode,
        int? excludeScoreId = null,
        CancellationToken ct = default)
    {
        var query = dbContext.Scores
            .AsNoTracking()
            .FilterValidScores()
            .FilterPassedScoreableScores()
            .Where(s => s.UserId == userId && s.GameMode == gameMode);

        if (excludeScoreId.HasValue)
        {
            var excludeId = excludeScoreId.Value;
            query = query.Where(s => s.Id != excludeId);
        }

        var hasAny = await query.AnyAsync(ct);
        if (!hasAny)
            return null;

        return await query.MaxAsync(s => (int?)s.MaxCombo, ct);
    }

    public async Task<List<Score>> GetUserBeatmapPassedScores(int userId, GameMode gameMode, string beatmapHash, CancellationToken ct = default)
    {
        return await dbContext.Scores
            .IgnoreAutoIncludes()
            .Where(s => s.UserId == userId && s.GameMode == gameMode && s.BeatmapHash == beatmapHash && s.IsPassed
                        && (s.SubmissionStatus == SubmissionStatus.Best || s.SubmissionStatus == SubmissionStatus.Submitted))
            .ToListAsync(ct);
    }

    public async Task<int?> GetUserIdByScoreId(int scoreId, CancellationToken ct = default)
    {
        return await dbContext.Scores
            .Where(p => p.Id == scoreId)
            .Select(p => (int?)p.UserId)
            .FirstOrDefaultAsync(ct);
    }
}
