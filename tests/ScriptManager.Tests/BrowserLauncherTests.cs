using ScriptManager.Core.Services;

namespace ScriptManager.Tests;

public class BrowserLauncherTests
{
    [Theory]
    [InlineData("file:///C:/report.html")]
    [InlineData("javascript:alert(1)")]
    [InlineData("invalid")]
    public void OpenUrl_RejectsNonWebTargets(string target)
    {
        Assert.Throws<ArgumentException>(() => BrowserLauncher.OpenUrl(target));
    }

    [Fact]
    public void OpenReport_RejectsNonHtmlAndMissingFiles()
    {
        Assert.Throws<FileNotFoundException>(() => BrowserLauncher.OpenReport(typeof(BrowserLauncher).Assembly.Location));
        Assert.Throws<FileNotFoundException>(() => BrowserLauncher.OpenReport(Guid.NewGuid() + ".html"));
    }
}
