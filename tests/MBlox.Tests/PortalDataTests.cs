using System.Text.Json;
using MBlox.Desktop.UI;

namespace MBlox.Tests;

public sealed class PortalDataTests
{
    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);

    [Fact]
    public void CommandsOnlyApplyToCurrentSnapshot()
    {
        const string message = """{"Revision":2,"Action":"play","Index":1}""";
        Assert.Null(PortalAction.Parse(message, 3));
        Assert.Equal(new PortalAction(2, "play", 1), PortalAction.Parse(message, 2));
        Assert.Null(PortalAction.Parse("{", 2));
        Assert.Null(PortalAction.Parse(JsonSerializer.Serialize(new PortalAction(2, "lookup", Query: new string('a', 81))), 2));
    }

    [Fact]
    public void MissingPresenceIsDifferentFromOffline()
    {
        var users = Json("""{"data":[{"id":7,"displayName":"A"},{"id":8,"displayName":"B"},{"id":9,"displayName":"C"}]}""");
        var status = Json("""{"userPresences":[{"userId":9,"userPresenceType":2,"lastLocation":"Game"},{"userId":7,"userPresenceType":0}]}""");
        var friends = SessionData.Friends(users, status).ToArray();
        Assert.Equal("Не в сети", friends[0].Detail);
        Assert.Equal("Статус недоступен", friends[1].Detail);
        Assert.True(friends[2].Online);
        Assert.Equal("Game", friends[2].Detail);
    }
}
