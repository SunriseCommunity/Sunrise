using Microsoft.EntityFrameworkCore;
using Sunrise.Server.Commands.ChatCommands.Moderation;
using Sunrise.Shared.Enums.Users;
using Sunrise.Tests.Abstracts;
using Sunrise.Tests.Services.Mock;
using Sunrise.Tests.Utils;

namespace Sunrise.Server.Tests.Commands.ChatCommands.Moderation;

[Collection("Integration tests collection")]
public class RestrictCommandTests(IntegrationDatabaseFixture fixture) : DatabaseTest(fixture)
{
    private readonly MockService _mocker = new();

    [Fact]
    public async Task TestRestrictWithModComment()
    {
        // Arrange
        var admin = _mocker.User.GetRandomUser();
        admin.Privilege = UserPrivilege.Admin;
        var session = CreateTestSession(await CreateTestUser(admin));

        var targetUser = await CreateTestUser();

        // Act
        await new RestrictCommand().Handle(session, null, $"{targetUser.Id} Test restriction reason | Test mod comment".Split(' '));

        // Assert
        var restriction = await Database.DbContext.Restrictions.AsNoTracking().SingleAsync(r => r.UserId == targetUser.Id);
        Assert.Equal("Test restriction reason", restriction.Reason);
        Assert.Equal("Test mod comment", restriction.ModComment);
        Assert.Equal("Test restriction reason", await Database.Users.Moderation.GetActiveRestrictionReason(targetUser.Id));
    }

    [Fact]
    public async Task TestRestrictWithoutModComment()
    {
        // Arrange
        var admin = _mocker.User.GetRandomUser();
        admin.Privilege = UserPrivilege.Admin;
        var session = CreateTestSession(await CreateTestUser(admin));

        var targetUser = await CreateTestUser();

        // Act
        await new RestrictCommand().Handle(session, null, $"{targetUser.Id} Test restriction reason".Split(' '));

        // Assert
        var restriction = await Database.DbContext.Restrictions.AsNoTracking().SingleAsync(r => r.UserId == targetUser.Id);
        Assert.Equal("Test restriction reason", restriction.Reason);
        Assert.Null(restriction.ModComment);
    }
}
