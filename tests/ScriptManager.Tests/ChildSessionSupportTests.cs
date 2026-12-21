using System.Security.Principal;
using ScriptManager.Core.Models;
using ScriptManager.Win32;

namespace ScriptManager.Tests;

public sealed class ChildSessionSupportTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreviewInput_HideRevokesKeyboardAndMouseUntilExplicitUnlock(bool gameMouse)
    {
        var input = new RdpChildSessionHost.PreviewInput();
        input.SetVisible(true);
        Assert.False(input.AllowInput);
        input.Toggle(readOnly: false);
        Assert.False(input.GameMouse);

        input.Toggle(readOnly: true);
        if (gameMouse) input.Toggle(readOnly: false);
        input.SetVisible(true); // Refreshing a visible preview preserves the user's choice.
        Assert.True(input.AllowInput);
        Assert.Equal(gameMouse, input.GameMouse);

        input.SetVisible(false);
        Assert.False(input.AllowInput);
        Assert.False(input.GameMouse);
        input.Toggle(readOnly: true); // A delayed click while hidden cannot unlock the next preview.
        input.SetVisible(false);
        input.SetVisible(true);
        Assert.True(input.ReadOnly);
        Assert.False(input.AllowInput);
        Assert.False(input.GameMouse);
        input.Toggle(readOnly: true);
        Assert.True(input.AllowInput);
        Assert.False(input.GameMouse);
    }

    [Theory]
    [InlineData("S-1-5-21-1111111111-2222222222-3333333333-1001", true)]
    [InlineData("S-1-12-1-1111111111-2222222222-3333333333-4444444444", true)]
    [InlineData("S-1-5-18", false)] // SYSTEM
    [InlineData("S-1-5-19", false)] // LOCAL SERVICE
    [InlineData("S-1-5-20", false)] // NETWORK SERVICE
    [InlineData("S-1-5-90-0-15", false)] // DWM-15
    [InlineData("S-1-5-96-0-15", false)] // UMFD-15
    public void IsUserAccountSid_AcceptsOnlyRealUsers(string sid, bool expected)
    {
        Assert.Equal(expected, ChildSessionProcessLauncher.IsUserAccountSid(new SecurityIdentifier(sid)));
    }

    [Fact]
    public void IsUserAccountSid_RejectsUnknownAccount()
    {
        Assert.False(ChildSessionProcessLauncher.IsUserAccountSid(null));
    }

    private static readonly Version Win11 = new(10, 0, 22631);

    [Fact]
    public void EvaluateSystemSupport_Rejects32BitWindows()
    {
        Assert.False(ChildSessionEnvironmentService.EvaluateSystemSupport(is64Bit: false, Win11, hasChildSessionApi: true));
    }

    [Fact]
    public void EvaluateSystemSupport_RejectsWindows7AndOlder()
    {
        Assert.False(ChildSessionEnvironmentService.EvaluateSystemSupport(is64Bit: true, new Version(6, 1, 7601), hasChildSessionApi: true));
    }

    [Fact]
    public void EvaluateSystemSupport_RequiresChildSessionApi()
    {
        Assert.False(ChildSessionEnvironmentService.EvaluateSystemSupport(is64Bit: true, Win11, hasChildSessionApi: false));
        Assert.True(ChildSessionEnvironmentService.EvaluateSystemSupport(is64Bit: true, Win11, hasChildSessionApi: true));
    }

    [Theory]
    [InlineData(@"C:\Windows\System32\termsrv.dll", true)]
    [InlineData(@"c:\windows\system32\TERMSRV.DLL", true)]
    [InlineData(@"C:\Program Files\RDP Wrapper\rdpwrap.dll", false)]
    [InlineData(@"C:\Windows\System32\rdpwrap.dll", false)]
    public void IsNativeTermServiceDll_DetectsReplacedServiceDll(string serviceDll, bool expected)
    {
        Assert.Equal(expected, ChildSessionEnvironmentService.IsNativeTermServiceDll(serviceDll, @"C:\Windows\System32"));
    }

    [Fact]
    public void DescribeRdpServiceState_NamesTheServiceDll()
    {
        Assert.Contains("ServiceDll=", ChildSessionEnvironmentService.DescribeRdpServiceState());
    }

    [Fact]
    public void CheckSystemSupport_AllowsThisMachine()
    {
        // The test machine is 64-bit Windows 10/11 with the Child Session API, whatever its edition.
        Assert.True(ChildSessionEnvironmentService.CheckSystemSupport().IsSupported);
    }

    [Fact]
    public void IsHomeEdition_UsesRemoteConnectionsPolicyWhenAvailable()
    {
        Assert.True(ChildSessionEnvironmentService.IsHomeEdition(false, "Professional", 0x30));
        Assert.False(ChildSessionEnvironmentService.IsHomeEdition(true, "Core", 0x65));
    }

    [Theory]
    [InlineData("Core", 0x65u)]
    [InlineData("CoreSingleLanguage", 0x64u)]
    [InlineData("CoreCountrySpecific", 0x63u)]
    [InlineData("CoreN", 0x62u)]
    [InlineData("Cloud", 0xB2u)]
    [InlineData("HomePremium", 0x03u)]
    [InlineData("Starter", 0x0Bu)]
    public void IsHomeEdition_FallbackDetectsHomeAndCoreEditions(string editionId, uint productType)
    {
        Assert.True(ChildSessionEnvironmentService.IsHomeEdition(null, editionId, productType));
        Assert.True(ChildSessionEnvironmentService.IsHomeEdition(null, editionId, null));
    }

    [Theory]
    [InlineData("Professional", 0x30u)]
    [InlineData("Enterprise", 0x04u)]
    [InlineData("Education", 0x79u)]
    [InlineData("ProfessionalWorkstation", 0xA1u)]
    [InlineData("ServerStandard", 0x07u)]
    public void IsHomeEdition_FallbackIgnoresProEnterpriseEducationServer(string editionId, uint productType)
    {
        Assert.False(ChildSessionEnvironmentService.IsHomeEdition(null, editionId, productType));
        Assert.False(ChildSessionEnvironmentService.IsHomeEdition(null, editionId, null));
    }

    [Fact]
    public void EnvironmentStatus_IsNotReadyWhenSystemVersionUnsupported()
    {
        var status = new ChildSessionEnvironmentStatus
        {
            IsWindows64Bit = true,
            IsSystemVersionSupported = false,
            SystemVersionDisplay = "Windows 11 Home",
            IsChildSessionsEnabled = true,
            IsTermServiceRunning = true,
            IsScheduleServiceRunning = true
        };

        Assert.False(status.IsReady);
    }

    [Fact]
    public void CheckSystemSupport_ReportsCurrentMachineWithoutThrowing()
    {
        var support = ChildSessionEnvironmentService.CheckSystemSupport();
        Assert.False(string.IsNullOrWhiteSpace(support.OsDisplayName));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    [InlineData(2, false)]
    [InlineData("1", true)]
    [InlineData("0", false)]
    [InlineData(null, false)]
    public void EvaluateRdpHardwareGpuPolicyValue_MatchesOnlyOne(object? rawValue, bool expected)
    {
        Assert.Equal(expected, ChildSessionEnvironmentService.EvaluateRdpHardwareGpuPolicyValue(rawValue));
    }

    [Theory]
    [InlineData("NVIDIA GeForce RTX 4070 Ti", "RTX 4070 Ti")]
    [InlineData("NVIDIA GeForce RTX 5090 Laptop GPU", "RTX 5090 Laptop GPU")]
    [InlineData("NVIDIA RTX A4000", "RTX A4000")]
    [InlineData("AMD Radeon RX 7900 XTX", "Radeon RX 7900 XTX")]
    [InlineData("Intel(R) Arc(TM) A770 Graphics", "Intel Arc A770 Graphics")]
    [InlineData("Intel(R) Graphics", "Intel Graphics")]
    public void ShortenGpuName_DropsTheVendor(string name, string expected)
    {
        Assert.Equal(expected, RdpChildSessionHost.ShortenGpuName(name));
    }

    [Theory]
    [InlineData(8, 120)]
    [InlineData(1, 120)]
    [InlineData(9, 60)]
    [InlineData(15, 60)]
    [InlineData(16, 60)]
    [InlineData(17, 30)]
    [InlineData(33, 30)]
    [InlineData(0, 30)]
    [InlineData("15", 30)]
    [InlineData(null, 30)]
    public void EvaluateSessionFrameRate_ReadsDwmFrameInterval(object? rawValue, int expected)
    {
        Assert.Equal(expected, ChildSessionEnvironmentService.EvaluateSessionFrameRate(rawValue));
    }

    [Theory]
    [InlineData(1000, 2000, true)]  // restarted in a new process
    [InlineData(1000, 0, true)]     // stopped, restart pending
    [InlineData(1000, 1000, false)] // same process: an ordinary disconnect
    [InlineData(1000, null, false)] // unreadable now
    [InlineData(null, 2000, false)] // not recorded at connect
    [InlineData(0, 2000, false)]    // was not running at connect
    public void IsTermServiceRestart_RequiresANewServiceProcess(int? atConnect, int? now, bool expected)
    {
        Assert.Equal(expected, ChildSessionEnvironmentService.IsTermServiceRestart(atConnect, now));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    [InlineData(null, false)]
    public void IsImageQualityAtLeastHigh_AcceptsHighAndLossless(object? rawValue, bool expected)
    {
        Assert.Equal(expected, ChildSessionEnvironmentService.IsImageQualityAtLeastHigh(rawValue));
    }

    [Fact]
    public void FormatRdpUser_PrefersMicrosoftAccountInternetIdentity()
    {
        var (domain, user) = RdpChildSessionHost.FormatRdpUser(
            isInternetIdentity: true,
            internetProvider: "MicrosoftAccount",
            internetPrincipal: "alice@outlook.com",
            upn: null,
            userDomain: "MYPC",
            userName: "alice");

        Assert.Equal("MicrosoftAccount", domain);
        Assert.Equal("alice@outlook.com", user);
    }

    [Fact]
    public void FormatRdpUser_UsesUpnForAzureAdAccounts()
    {
        var (domain, user) = RdpChildSessionHost.FormatRdpUser(
            isInternetIdentity: false,
            internetProvider: null,
            internetPrincipal: null,
            upn: "alice@contoso.com",
            userDomain: "AzureAD",
            userName: "AliceSmith");

        Assert.Equal("AzureAD", domain);
        Assert.Equal("alice@contoso.com", user);
    }

    [Fact]
    public void FormatRdpUser_UsesDomainAndUserNameForLocalAndAdAccounts()
    {
        var (domain, user) = RdpChildSessionHost.FormatRdpUser(
            isInternetIdentity: false,
            internetProvider: null,
            internetPrincipal: null,
            upn: null,
            userDomain: "MYPC",
            userName: "bob");

        Assert.Equal("MYPC", domain);
        Assert.Equal("bob", user);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    [InlineData(null, true)]
    [InlineData("0", true)]
    public void EvaluateLimitBlankPasswordUseValue_TreatsMissingOrInvalidAsBlocked(object? rawValue, bool expected)
    {
        Assert.Equal(expected, RdpChildSessionHost.EvaluateLimitBlankPasswordUseValue(rawValue));
    }

    [Theory]
    [InlineData("", true, true)]
    [InlineData(null, true, true)]
    [InlineData("", false, false)]
    [InlineData("secret", true, false)]
    [InlineData("secret", false, false)]
    public void ShouldRejectBlankPassword_OnlyWhenBlankAndPolicyBlocks(string? password, bool blocked, bool expected)
    {
        Assert.Equal(expected, RdpChildSessionHost.ShouldRejectBlankPassword(password, blocked));
    }

    [Fact]
    public void BlankPasswordBlockedException_IsInvalidOperationWithLocalizedMessage()
    {
        var ex = new BlankPasswordBlockedException();
        Assert.IsAssignableFrom<InvalidOperationException>(ex);
        // Other tests switch the UI language in parallel, so only check that the key was resolved.
        Assert.False(string.IsNullOrWhiteSpace(ex.Message));
        Assert.NotEqual("Child_BlankPasswordBlocked", ex.Message);
    }

    [Fact]
    public void ResolveCurrentRdpUser_ReturnsNonEmptyUserName()
    {
        var (_, userName) = RdpChildSessionHost.ResolveCurrentRdpUser();
        Assert.False(string.IsNullOrWhiteSpace(userName));
    }

    [Fact]
    public void BuildSchtasksCliCreateArguments_FormatsSystemTaskWithoutXml()
    {
        var args = ChildSessionProcessLauncher.BuildSchtasksCliCreateArguments(
            "OKManager_ChildAgent_abc",
            @"C:\Program Files\OK-Manager\OK-Manager.exe",
            6,
            "OKManager.ChildAgent.123");

        Assert.Contains("/Create", args);
        Assert.Contains("/TN \"OKManager_ChildAgent_abc\"", args);
        Assert.Contains("/RU SYSTEM", args);
        Assert.Contains("/RL HIGHEST", args);
        Assert.Contains("--launch-child-agent 6 OKManager.ChildAgent.123", args);
        Assert.DoesNotContain("/XML", args);
    }

    [Fact]
    public void BuildOneShotServiceBinaryPath_QuotesExePipeAndServiceName()
    {
        var binPath = ChildSessionProcessLauncher.BuildOneShotServiceBinaryPath(
            @"C:\Program Files\OK-Manager\OK-Manager.exe",
            6,
            "OKManager.ChildAgent.123",
            "OKManagerChildAgent_abc");

        Assert.Equal(
            "\"C:\\Program Files\\OK-Manager\\OK-Manager.exe\" --launch-child-agent-service 6 \"OKManager.ChildAgent.123\" \"OKManagerChildAgent_abc\"",
            binPath);
    }

    [Fact]
    public void ComputeScaledViewportBounds_PreservesAspectRatioAndCenters()
    {
        // Exact 16:9 fit fills edge-to-edge.
        var full = RdpChildSessionHost.ComputeScaledViewportBounds(new System.Drawing.Size(1920, 1080), 1920, 1080);
        Assert.Equal(new System.Drawing.Rectangle(0, 0, 1920, 1080), full);

        // Ultrawide container pillarboxes horizontally.
        var ultrawide = RdpChildSessionHost.ComputeScaledViewportBounds(new System.Drawing.Size(2560, 1080), 1920, 1080);
        Assert.Equal(new System.Drawing.Rectangle(320, 0, 1920, 1080), ultrawide);

        // Narrower container letterboxes vertically.
        var narrow = RdpChildSessionHost.ComputeScaledViewportBounds(new System.Drawing.Size(1280, 900), 1920, 1080);
        Assert.Equal(new System.Drawing.Rectangle(0, 90, 1280, 720), narrow);
    }

    [Fact]
    public void ComputeRdpScaling_UsesSmartSizingWhenDownscalingAndExactZoomWhenUpscaling()
    {
        // Downscaling or 1:1 uses SmartSizing at 100%.
        Assert.Equal((true, 100u), RdpChildSessionHost.ComputeRdpScaling(new System.Drawing.Size(1280, 720), 1920, 1080));
        Assert.Equal((true, 100u), RdpChildSessionHost.ComputeRdpScaling(new System.Drawing.Size(1920, 1080), 1920, 1080));

        // Upscaling requests the exact integer ZoomLevel percentage that fits (fallback to 25% steps happens in COM call if needed).
        Assert.Equal((false, 133u), RdpChildSessionHost.ComputeRdpScaling(new System.Drawing.Size(2560, 1440), 1920, 1080));
        Assert.Equal((false, 194u), RdpChildSessionHost.ComputeRdpScaling(new System.Drawing.Size(5120, 2101), 1920, 1080));
        Assert.Equal((false, 200u), RdpChildSessionHost.ComputeRdpScaling(new System.Drawing.Size(5120, 2160), 1920, 1080));
    }

    [Fact]
    public void ComputeInitialWindowSize_MatchesDesktopAspectRatioWithZeroBlackBars()
    {
        var wa = new System.Drawing.Rectangle(0, 0, 5120, 2160);
        var size = RdpChildSessionHost.ComputeInitialWindowSize(1920, 1080, topBarHeight: 57, borderThickness: 1, wa);
        // Inner viewport should be exact 1920x1080 (16:9) on a 5120x2160 monitor.
        Assert.Equal(1922, size.Width);
        Assert.Equal(1080 + 57 + 2, size.Height);
    }

    [Fact]
    public void ShouldShowFullScreenExitOverlay_RevealsAtTopCenterAndHidesWhenLeavingOrUnfocused()
    {
        var screen = new System.Drawing.Rectangle(0, 0, 1920, 1080);
        var overlay = new System.Drawing.Rectangle(860, 14, 200, 44);

        // Top-center (generous 48px vertical band) triggers reveal.
        Assert.True(RdpChildSessionHost.ShouldShowFullScreenExitOverlay(
            new System.Drawing.Point(960, 36), screen, overlay, currentlyVisible: false, isHostForeground: true, elapsedSinceLeftMs: 1000));

        // Far top-left corner does not trigger reveal.
        Assert.False(RdpChildSessionHost.ShouldShowFullScreenExitOverlay(
            new System.Drawing.Point(40, 10), screen, overlay, currentlyVisible: false, isHostForeground: true, elapsedSinceLeftMs: 1000));

        // Moving onto the visible button keeps it shown.
        Assert.True(RdpChildSessionHost.ShouldShowFullScreenExitOverlay(
            new System.Drawing.Point(960, 36), screen, overlay, currentlyVisible: true, isHostForeground: true, elapsedSinceLeftMs: 1000));

        // Leaving keeps it during 600ms grace period, then hides.
        Assert.True(RdpChildSessionHost.ShouldShowFullScreenExitOverlay(
            new System.Drawing.Point(960, 400), screen, overlay, currentlyVisible: true, isHostForeground: true, elapsedSinceLeftMs: 400));
        Assert.False(RdpChildSessionHost.ShouldShowFullScreenExitOverlay(
            new System.Drawing.Point(960, 400), screen, overlay, currentlyVisible: true, isHostForeground: true, elapsedSinceLeftMs: 700));

        // Losing foreground hides immediately even at top-center.
        Assert.False(RdpChildSessionHost.ShouldShowFullScreenExitOverlay(
            new System.Drawing.Point(960, 10), screen, overlay, currentlyVisible: true, isHostForeground: false, elapsedSinceLeftMs: 0));
    }

    [Theory]
    [InlineData("#32770", @"C:\WINDOWS\SystemApps\MicrosoftWindows.Client.CoreAI_cw5n1h2txyewy\ClickToDo.exe", true)]
    [InlineData("#32770", @"C:\Windows\SystemApps\MicrosoftWindows.Client.AIX_cw5n1h2txyewy\AIXHost.exe", true)]
    [InlineData("#32770", @"C:\Windows\SystemApps\MicrosoftWindows.Client.CBS_cw5n1h2txyewy\TextInputHost.exe", true)]
    [InlineData("#32770", @"C:\Program Files\Game\game.exe", false)]
    [InlineData("#32770", @"OK-Manager", false)]
    [InlineData("#32770", @"C:\Windows\SystemApps\MicrosoftWindows.Client.CoreAI_cw5n1h2txyewy\readme.txt", false)]
    [InlineData("CabinetWClass", @"C:\Windows\SystemApps\MicrosoftWindows.Client.CoreAI_cw5n1h2txyewy\ClickToDo.exe", false)]
    [InlineData("#32770", "", false)]
    public void IsSystemAppsLaunchErrorDialog_MatchesOnlySystemAppsExeDialogs(string className, string title, bool expected)
    {
        Assert.Equal(expected, SystemAppsErrorDialogDismisser.IsSystemAppsLaunchErrorDialog(className, title, @"C:\Windows"));
    }

    [Fact]
    public void FallbackLoopbackCredential_RoundTripsEncryptedAndDeletesCleanly()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"ok-manager-cred-test-{Guid.NewGuid():N}.bin");
        try
        {
            Assert.False(RdpChildSessionHost.TryReadFallbackLoopbackCredential(out _, out _, tempFile));

            Assert.True(RdpChildSessionHost.TryWriteFallbackLoopbackCredential(@"DESKTOP-TEST\alice", "s3cr3t!P@ss", tempFile));
            Assert.True(File.Exists(tempFile));

            // Ciphertext on disk must not contain the plaintext password.
            var raw = File.ReadAllBytes(tempFile);
            Assert.DoesNotContain("s3cr3t!P@ss", System.Text.Encoding.UTF8.GetString(raw));

            Assert.True(RdpChildSessionHost.TryReadFallbackLoopbackCredential(out var user, out var pass, tempFile));
            Assert.Equal(@"DESKTOP-TEST\alice", user);
            Assert.Equal("s3cr3t!P@ss", pass);

            // Blank password is also supported (for passwordless accounts when allowed).
            Assert.True(RdpChildSessionHost.TryWriteFallbackLoopbackCredential(@"DESKTOP-TEST\bob", "", tempFile));
            Assert.True(RdpChildSessionHost.TryReadFallbackLoopbackCredential(out user, out pass, tempFile));
            Assert.Equal(@"DESKTOP-TEST\bob", user);
            Assert.Equal("", pass);

            // Corrupted file fails gracefully.
            File.WriteAllBytes(tempFile, [1, 2, 3, 4, 5]);
            Assert.False(RdpChildSessionHost.TryReadFallbackLoopbackCredential(out _, out _, tempFile));

            Assert.True(RdpChildSessionHost.TryDeleteFallbackLoopbackCredential(tempFile));
            Assert.False(File.Exists(tempFile));
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void ComputeScaledViewportBounds_PortraitSecondaryMonitor_ScalesToFitWidthWithoutClipping()
    {
        // Issue #61: 1920x1080 child session on a 1200x1920 portrait secondary monitor.
        var (useSmartSizing, zoom) = RdpChildSessionHost.ComputeRdpScaling(new System.Drawing.Size(1200, 1920), 1920, 1080);
        Assert.True(useSmartSizing);
        Assert.Equal(100u, zoom);

        var bounds = RdpChildSessionHost.ComputeScaledViewportBounds(new System.Drawing.Size(1200, 1920), 1920, 1080);
        Assert.Equal(1200, bounds.Width);
        Assert.Equal(675, bounds.Height);
        Assert.Equal(0, bounds.X);
        Assert.True(bounds.Y > 0 && bounds.Bottom <= 1920);
    }

    [Fact]
    public void ComputeMiniWindowBounds_MatchesAspectRatioAndAnchorsBottomRight()
    {
        var wa = new System.Drawing.Rectangle(0, 0, 2560, 1540);
        var bounds = RdpChildSessionHost.ComputeMiniWindowBounds(1920, 1080, topBarHeight: 28, borderThickness: 1, wa, targetViewportWidth: 420, margin: 20);

        // Viewport 420x236 + 2px border + 28px top bar = 422x266
        Assert.Equal(422, bounds.Width);
        Assert.Equal(266, bounds.Height);
        Assert.Equal(wa.Right - 422 - 20, bounds.X);
        Assert.Equal(wa.Bottom - 266 - 20, bounds.Y);
        Assert.True(wa.Contains(bounds));
    }

    [Theory]
    [InlineData(false, false, true, true, false)]
    [InlineData(true, false, true, false, false)]
    [InlineData(false, true, true, true, false)]
    [InlineData(false, false, false, false, true)]
    [InlineData(false, true, false, false, false)]
    [InlineData(true, false, false, true, false)]
    public void ResolveInputModeToggle_ReadOnlyAndGameMouseAreMutuallyExclusive(
        bool currentReadOnly,
        bool currentGameMouse,
        bool togglingReadOnly,
        bool expectedReadOnly,
        bool expectedGameMouse)
    {
        var (nextReadOnly, nextGameMouse) = RdpChildSessionHost.ResolveInputModeToggle(
            currentReadOnly,
            currentGameMouse,
            togglingReadOnly);

        Assert.Equal(expectedReadOnly, nextReadOnly);
        Assert.Equal(expectedGameMouse, nextGameMouse);
    }
}
