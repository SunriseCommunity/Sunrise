using System.Text;
using Microsoft.EntityFrameworkCore;
using Sunrise.Shared.Database.Models.Events;
using Sunrise.Shared.Database.Objects;
using Sunrise.Shared.Enums.Users;
using Sunrise.Tests.Abstracts;
using Sunrise.Tests.Services.Mock;

namespace Sunrise.Shared.Tests.Services;

[Collection("Integration tests collection")]
public class UserModerationServiceTests(IntegrationDatabaseFixture fixture) : DatabaseTest(fixture)
{
    private readonly MockService _mocker = new();

    [Fact]
    public async Task RestrictPlayerKeepsModCommentFromRestrictedUser()
    {
        var admin = _mocker.User.GetRandomUser();
        admin.Privilege = UserPrivilege.Admin;
        await CreateTestUser(admin);

        var targetUser = await CreateTestUser();
        var targetSession = CreateTestSession(targetUser);

        var result = await Database.Users.Moderation.RestrictPlayer(targetUser.Id, admin.Id, "Test restriction reason", modComment: "Test mod comment");

        Assert.True(result.IsSuccess);

        var restriction = await Database.DbContext.Restrictions.AsNoTracking().SingleAsync(r => r.UserId == targetUser.Id);
        Assert.Equal("Test mod comment", restriction.ModComment);
        Assert.Equal("Test restriction reason", await Database.Users.Moderation.GetActiveRestrictionReason(targetUser.Id));

        var (_, restrictEvents) = await Database.Events.Users.GetUserEvents(targetUser.Id,
            new QueryOptions
            {
                QueryModifier = q => q.Cast<EventUser>().Where(e => e.EventType == UserEventType.Restrict)
            });
        Assert.Contains("Test mod comment", Assert.Single(restrictEvents).JsonData);

        var notification = Encoding.UTF8.GetString(targetSession.GetContent());
        Assert.Contains("Test restriction reason", notification);
        Assert.DoesNotContain("Test mod comment", notification);
    }
}
