using System.Net;
using Microsoft.AspNetCore.Mvc;
using Sunrise.API.Objects.Keys;
using Sunrise.Shared.Database.Models;
using Sunrise.Shared.Database.Models.Users;
using Sunrise.Shared.Enums.Scores;
using Sunrise.Shared.Enums.Users;
using Sunrise.Tests.Abstracts;
using Sunrise.Tests.Extensions;
using Sunrise.Tests.Services.Mock;
using Sunrise.Tests.Utils;
using Sunrise.Tests;

namespace Sunrise.Server.Tests.API.ScoreController;

[Collection("Integration tests collection")]
public class ApiScoreGetScoreReplayTests(IntegrationDatabaseFixture fixture) : ApiTest(fixture)
{
    private readonly MockService _mocker = new();

    [Fact]
    public async Task TestGetScoreReplay()
    {
        // Arrange
        var client = App.CreateClient().UseClient("api").UseUserAuthToken(await GetUserAuthTokens());

        var score = await CreateTestScore();

        // Act
        var response = await client.GetAsync($"score/{score.Id}/replay");

        // Assert
        response.EnsureSuccessStatusCode();
        Assert.Equal("application/octet-stream", response.Content.Headers.ContentType?.MediaType);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    public async Task TestGetNotExistingScoreReplay(object id)
    {
        // Arrange
        var client = App.CreateClient().UseClient("api").UseUserAuthToken(await GetUserAuthTokens());

        // Act
        var response = await client.GetAsync($"score/{id}/replay");

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var responseString = await response.Content.ReadFromJsonAsyncWithAppConfig<ProblemDetails>();

        Assert.Equal(ApiErrorResponse.Title.ValidationError, responseString?.Title);
    }

    [Fact]
    public async Task TestGetInvalidScoreReplay()
    {
        // Arrange
        var client = App.CreateClient().UseClient("api").UseUserAuthToken(await GetUserAuthTokens());

        // Act
        var response = await client.GetAsync("score/invalid/replay");

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task TestGetScoreReplayUnauthorized()
    {
        // Arrange
        var client = App.CreateClient().UseClient("api");

        var score = await CreateTestScore();

        // Act
        var response = await client.GetAsync($"score/{score.Id}/replay");

        // Assert
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TestGetScoreReplayNotExistingReplay()
    {
        // Arrange
        var client = App.CreateClient().UseClient("api").UseUserAuthToken(await GetUserAuthTokens());

        var score = await CreateTestScore(false);

        // Act
        var response = await client.GetAsync($"score/{score.Id}/replay");

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var responseString = await response.Content.ReadFromJsonAsyncWithAppConfig<ProblemDetails>();

        Assert.Equal(ApiErrorResponse.Title.ValidationError, responseString?.Title);
    }

    [Fact]
    public async Task TestGetScoreReplayOfRestrictedPlayer()
    {
        // Arrange
        var client = App.CreateClient().UseClient("api").UseUserAuthToken(await GetUserAuthTokens());

        var user = await CreateTestUser();
        var score = await CreateTestScore(user);

        await Database.Users.Moderation.RestrictPlayer(user.Id, null, "Test");

        // Act
        var response = await client.GetAsync($"score/{score.Id}/replay");

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
    [Fact]
    public async Task TestAdminGetScoreReplayOfRestrictedPlayer()
    {
        // Arrange
        var client = App.CreateClient().UseClient("api").UseUserAuthToken(await GetUserAuthTokens(await CreateAdminUser()));

        var user = await CreateTestUser();
        var score = await CreateTestScore(user);

        await Database.Users.Moderation.RestrictPlayer(user.Id, null, "Test");

        // Act
        var response = await client.GetAsync($"score/{score.Id}/replay");

        // Assert
        response.EnsureSuccessStatusCode();
        Assert.Equal("application/octet-stream", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task TestGetScoreReplayOfDeletedScore()
    {
        // Arrange
        var client = App.CreateClient().UseClient("api").UseUserAuthToken(await GetUserAuthTokens());

        var score = await CreateDeletedTestScore();

        // Act
        var response = await client.GetAsync($"score/{score.Id}/replay");

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task TestAdminGetScoreReplayOfDeletedScore()
    {
        // Arrange
        var client = App.CreateClient().UseClient("api").UseUserAuthToken(await GetUserAuthTokens(await CreateAdminUser()));

        var score = await CreateDeletedTestScore();

        // Act
        var response = await client.GetAsync($"score/{score.Id}/replay");

        // Assert
        response.EnsureSuccessStatusCode();
        Assert.Equal("application/octet-stream", response.Content.Headers.ContentType?.MediaType);
    }

    private async Task<User> CreateAdminUser()
    {
        var admin = _mocker.User.GetRandomUser();
        admin.Privilege = UserPrivilege.Admin;
        return await CreateTestUser(admin);
    }

    private async Task<Score> CreateDeletedTestScore()
    {
        var score = await CreateTestScore();
        score.SubmissionStatus = SubmissionStatus.Deleted;
        await Database.Scores.UpdateScore(score);
        return score;
    }
}