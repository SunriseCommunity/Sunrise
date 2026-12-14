using System.Net;
using Sunrise.API.Serializable.Response;
using Sunrise.Shared.Database.Models.Users;
using Sunrise.Shared.Enums.Beatmaps;
using Sunrise.Shared.Enums.Users;
using Sunrise.Shared.Extensions.Beatmaps;
using Sunrise.Tests.Abstracts;
using Sunrise.Tests.Extensions;
using Sunrise.Tests.Services.Mock;
using Sunrise.Tests.Utils;
using Sunrise.Tests;

namespace Sunrise.Server.Tests.API.ScoreController;

[Collection("Integration tests collection")]
public class ApiScoreGetScoreTopAdminTests(IntegrationDatabaseFixture fixture) : ApiTest(fixture)
{
    private readonly MockService _mocker = new();

    public static IEnumerable<object[]> GetBeatmapStatuses()
    {
        return Enum.GetValues(typeof(BeatmapStatus)).Cast<BeatmapStatus>().Select(status => new object[]
        {
            status
        });
    }

    [Fact]
    public async Task TestGetTopScoresAdminUnauthorized()
    {
        // Arrange
        var client = App.CreateClient().UseClient("api");

        // Act
        var response = await client.GetAsync("score/top/admin");

        // Assert
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TestGetTopScoresAdminForbiddenForRegularUser()
    {
        // Arrange
        var client = App.CreateClient().UseClient("api").UseUserAuthToken(await GetUserAuthTokens());

        // Act
        var response = await client.GetAsync("score/top/admin");

        // Assert
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Theory]
    [MemberData(nameof(GetBeatmapStatuses))]
    public async Task TestGetTopScoresAdminIncludesScoreableStatuses(BeatmapStatus status)
    {
        // Arrange
        var client = App.CreateClient().UseClient("api").UseUserAuthToken(await GetUserAuthTokens(await CreateAdminUser()));

        var gamemode = _mocker.Score.GetRandomGameMode();

        var user = await CreateTestUser();
        var score = _mocker.Score.GetBestScoreableRandomScore();
        score.UserId = user.Id;
        score.GameMode = gamemode;
        score.SetBeatmapStatus(status);

        await Database.Scores.AddScore(score);

        // Act
        var response = await client.GetAsync($"score/top/admin?mode={(int)gamemode}&limit=1");

        // Assert
        response.EnsureSuccessStatusCode();
        var scores = await response.Content.ReadFromJsonAsyncWithAppConfig<CursorScoresResponse>();
        Assert.NotNull(scores);
        Assert.Null(scores.NextCursor);

        if (BeatmapStatusExtensions.ScoreableStatuses.Contains(status))
        {
            Assert.Single(scores.Scores);
            Assert.Equal(score.Id, scores.Scores.First().Id);
        }
        else
        {
            Assert.Empty(scores.Scores);
        }
    }

    [Fact]
    public async Task TestGetTopScoresAdminIncludesLovedInIdOrder()
    {
        // Arrange
        var client = App.CreateClient().UseClient("api").UseUserAuthToken(await GetUserAuthTokens(await CreateAdminUser()));

        var gamemode = _mocker.Score.GetRandomGameMode();

        var rankedScore = _mocker.Score.GetBestScoreableRandomScore();
        rankedScore.UserId = (await CreateTestUser()).Id;
        rankedScore.GameMode = gamemode;
        rankedScore.PerformancePoints = 100;
        await Database.Scores.AddScore(rankedScore);

        var lovedScore = _mocker.Score.GetBestScoreableRandomScore();
        lovedScore.UserId = (await CreateTestUser()).Id;
        lovedScore.GameMode = gamemode;
        lovedScore.PerformancePoints = 200;
        lovedScore.SetBeatmapStatus(BeatmapStatus.Loved);
        await Database.Scores.AddScore(lovedScore);

        // Act
        var response = await client.GetAsync($"score/top/admin?mode={(int)gamemode}&limit=15");
        var publicResponse = await client.GetAsync($"score/top?mode={(int)gamemode}&limit=15");

        // Assert
        response.EnsureSuccessStatusCode();
        var scores = await response.Content.ReadFromJsonAsyncWithAppConfig<CursorScoresResponse>();
        Assert.NotNull(scores);
        Assert.Equal([rankedScore.Id, lovedScore.Id], scores.Scores.Select(s => s.Id));

        publicResponse.EnsureSuccessStatusCode();
        var publicScores = await publicResponse.Content.ReadFromJsonAsyncWithAppConfig<ScoresResponse>();
        Assert.NotNull(publicScores);
        Assert.Equal([rankedScore.Id], publicScores.Scores.Select(s => s.Id));
    }

    [Fact]
    public async Task TestGetTopScoresAdminCursorWalksAllScoresOnce()
    {
        // Arrange
        var client = App.CreateClient().UseClient("api").UseUserAuthToken(await GetUserAuthTokens(await CreateAdminUser()));

        var gamemode = _mocker.Score.GetRandomGameMode();
        var expectedIds = new List<int>();

        for (var i = 0; i < 7; i++)
        {
            var score = _mocker.Score.GetBestScoreableRandomScore();
            score.UserId = (await CreateTestUser()).Id;
            score.GameMode = gamemode;
            await Database.Scores.AddScore(score);
            expectedIds.Add(score.Id);
        }

        // Act
        var seenIds = new List<int>();
        int? cursor = null;
        var requests = 0;

        do
        {
            var url = $"score/top/admin?mode={(int)gamemode}&limit=2" + (cursor != null ? $"&cursor={cursor}" : "");
            var response = await client.GetAsync(url);
            response.EnsureSuccessStatusCode();

            var page = await response.Content.ReadFromJsonAsyncWithAppConfig<CursorScoresResponse>();
            Assert.NotNull(page);

            seenIds.AddRange(page.Scores.Select(s => s.Id));
            cursor = page.NextCursor;
            requests++;
        } while (cursor != null && requests < 10);

        // Assert
        Assert.Equal(4, requests);
        Assert.Equal(expectedIds, seenIds);
    }

    [Fact]
    public async Task TestGetTopScoresAdminCursorDoesNotSurfaceNonBestPlay()
    {
        // Arrange
        var client = App.CreateClient().UseClient("api").UseUserAuthToken(await GetUserAuthTokens(await CreateAdminUser()));

        var gamemode = _mocker.Score.GetRandomGameMode();
        var user = await CreateTestUser();
        var beatmapId = _mocker.GetRandomInteger();

        var bestScore = _mocker.Score.GetBestScoreableRandomScore();
        bestScore.UserId = user.Id;
        bestScore.GameMode = gamemode;
        bestScore.BeatmapId = beatmapId;
        bestScore.PerformancePoints = 1000;
        bestScore.TotalScore = 1_000_000;
        await Database.Scores.AddScore(bestScore);

        var worseScore = _mocker.Score.GetBestScoreableRandomScore();
        worseScore.UserId = user.Id;
        worseScore.GameMode = gamemode;
        worseScore.BeatmapId = beatmapId;
        worseScore.BeatmapHash = bestScore.BeatmapHash;
        worseScore.PerformancePoints = 10;
        worseScore.TotalScore = 1;
        await Database.Scores.AddScore(worseScore);

        var otherScore = _mocker.Score.GetBestScoreableRandomScore();
        otherScore.UserId = (await CreateTestUser()).Id;
        otherScore.GameMode = gamemode;
        otherScore.PerformancePoints = 500;
        await Database.Scores.AddScore(otherScore);

        // Act
        var first = await (await client.GetAsync($"score/top/admin?mode={(int)gamemode}&limit=1"))
            .Content.ReadFromJsonAsyncWithAppConfig<CursorScoresResponse>();
        Assert.NotNull(first?.NextCursor);

        var rest = await (await client.GetAsync($"score/top/admin?mode={(int)gamemode}&limit=10&cursor={first.NextCursor}"))
            .Content.ReadFromJsonAsyncWithAppConfig<CursorScoresResponse>();

        // Assert
        Assert.Equal(bestScore.Id, first.Scores.Single().Id);
        Assert.NotNull(rest);
        Assert.Equal([otherScore.Id], rest.Scores.Select(s => s.Id));
        Assert.Null(rest.NextCursor);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("-1")]
    public async Task TestGetTopScoresAdminInvalidCursor(string cursor)
    {
        // Arrange
        var client = App.CreateClient().UseClient("api").UseUserAuthToken(await GetUserAuthTokens(await CreateAdminUser()));

        // Act
        var response = await client.GetAsync($"score/top/admin?cursor={cursor}");

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private async Task<User> CreateAdminUser()
    {
        var admin = _mocker.User.GetRandomUser();
        admin.Privilege = UserPrivilege.Admin;
        return await CreateTestUser(admin);
    }
}
