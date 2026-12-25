using Bevel.Pal.Abstractions;
using Xunit;

namespace Bevel.Pal.MacOS.Tests;

public class SessionScriptTests
{
    /// <summary>AppleScript only accepts a raw event as an 8-character class and id.</summary>
    [Theory, InlineData(LogoutKind.LogOut), InlineData(LogoutKind.Restart), InlineData(LogoutKind.Shutdown)]
    public void Session_events_name_their_class_and_id(LogoutKind kind)
        => Assert.Matches("«event aevt[a-z]{4}»$", MacOSShellSession.SessionScript(kind));

    [Fact]
    public void Lock_has_no_script() => Assert.Null(MacOSShellSession.SessionScript(LogoutKind.Lock));
}
