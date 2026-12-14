using DesktopOrganizer.Core;

namespace DesktopOrganizer.Tests;

/// <summary>启动身份：同一程序的多份入口必须得到相同键，不同启动方式必须区分开。</summary>
public class LaunchIdentityTests
{
    private const string Target = @"C:\Program Files\Docker\Docker\Docker Desktop.exe";

    [Fact]
    public void MachineAndUserStartMenuShortcutsShareOneIdentity()
    {
        var machine = LaunchIdentity.Of("Docker Desktop",
            @"C:\ProgramData\Microsoft\Windows\Start Menu\Docker Desktop.lnk", Target, null);
        var user = LaunchIdentity.Of("Docker Desktop",
            @"C:\Users\demo\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Docker Desktop.lnk", Target, null);

        Assert.NotNull(machine);
        Assert.Equal(machine, user);
    }

    [Fact]
    public void DifferentDisplayNamesStaySeparate()
    {
        var plain = LaunchIdentity.Of("Docker Desktop", @"C:\Fixture\docker.lnk", Target, null);
        var admin = LaunchIdentity.Of("Docker Desktop (Admin)", @"C:\Fixture\docker-admin.lnk", Target, null);

        Assert.NotEqual(plain, admin);
    }

    [Fact]
    public void DifferentTargetsStaySeparate()
    {
        var first = LaunchIdentity.Of("Tool", @"C:\Fixture\tool.lnk", @"C:\Fixture\a.exe", null);
        var second = LaunchIdentity.Of("Tool", @"C:\Fixture\tool.lnk", @"C:\Fixture\b.exe", null);

        Assert.NotEqual(first, second);
    }

    [Fact]
    public void ArgumentsKeepTheEntryApart()
    {
        var plain = LaunchIdentity.Of("Browser", @"C:\Fixture\browser.lnk", Target, null);
        var parameterized = LaunchIdentity.Of("Browser", @"C:\Fixture\browser.lnk", Target, null, hasArguments: true);

        Assert.NotEqual(plain, parameterized);
    }

    [Fact]
    public void AppUserModelIdOutranksTargetsAndPaths()
    {
        var shortcut = LaunchIdentity.Of("Calculator", @"C:\Fixture\calc.lnk", @"C:\Fixture\calc.exe", "Microsoft.WindowsCalculator");
        var packaged = LaunchIdentity.Of("Calculator", @"shell:AppsFolder\Microsoft.WindowsCalculator",
            @"C:\Fixture\calc.exe", "Microsoft.WindowsCalculator");

        Assert.Equal(shortcut, packaged);
    }

    [Fact]
    public void PathComparisonIgnoresCaseSeparatorsAndQuotes()
    {
        var first = LaunchIdentity.Of("Docker Desktop", @"C:\Fixture\docker.lnk", Target, null);
        var second = LaunchIdentity.Of("  Docker   Desktop ", @"C:\Fixture\docker.lnk",
            "  \"c:/program files/docker/docker/docker desktop.exe\"  ", null);

        Assert.Equal(first, second);
    }

    [Fact]
    public void MissingNameOrTargetDoesNotMerge()
    {
        Assert.Null(LaunchIdentity.Of("  ", @"C:\Fixture\app.lnk", Target, null));
        Assert.Null(LaunchIdentity.Of("App", null, null, null));
    }
}
