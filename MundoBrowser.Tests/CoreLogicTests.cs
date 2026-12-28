using System.IO;
using MundoBrowser.Helpers;
using MundoBrowser.Interfaces;
using MundoBrowser.Models;
using MundoBrowser.Services;
using Xunit;

namespace MundoBrowser.Tests;

public sealed class CoreLogicTests
{
    private sealed class FakeAppSettingsService : IAppSettingsService
    {
        public AppSettings Current { get; } = new();
        public event Action<AppSettings>? SettingsChanged;

        public void Update(Action<AppSettings> update)
        {
            update(Current);
            SettingsChanged?.Invoke(Current);
        }
    }

    [Theory]
    [InlineData("https://doubleclick.net/ad.js", true, true)]
    [InlineData("https://sub.googlesyndication.com/pagead/js/adsbygoogle.js", true, true)]
    [InlineData("http://www.google-analytics.com/collect?v=1", true, true)]
    [InlineData("https://www.youtube.com/pagead/lvz", true, true)]
    [InlineData("https://www.youtube.com/api/stats/ads?ver=2", true, true)]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ", true, false)]
    [InlineData("https://cdn.cookielaw.org/scripttemplates/otSDKStub.js", true, true)]
    [InlineData("https://cdn.cookielaw.org/scripttemplates/otSDKStub.js", false, false)]
    [InlineData("https://github.com/user/repo", true, false)]
    [InlineData("data:image/png;base64,iVBORw0KGgo=", true, false)]
    [InlineData("about:blank", true, false)]
    public void AdBlocker_ShouldBlockUrl_EvaluatesExpectedResult(string url, bool cookieBlockerActive, bool expectedBlocked)
    {
        var settings = new FakeAppSettingsService();
        var adBlocker = new AdBlockerService(settings);

        bool actual = adBlocker.ShouldBlockUrl(url, cookieBlockerActive);

        Assert.Equal(expectedBlocked, actual);
    }

    [Fact]
    public void AdBlocker_SiteWhitelist_TogglesProtectionCorrectly()
    {
        var settings = new FakeAppSettingsService();
        var adBlocker = new AdBlockerService(settings);
        const string siteUrl = "https://www.example.com/articles/123";

        Assert.Equal("example.com", adBlocker.GetSiteHost(siteUrl));
        Assert.True(adBlocker.IsAdBlockerEnabledForSite(siteUrl));
        Assert.False(adBlocker.IsProtectionDisabledForSite(siteUrl));

        adBlocker.SetProtectionDisabledForSite(siteUrl, disabled: true);

        Assert.False(adBlocker.IsAdBlockerEnabledForSite("https://sub.example.com/page"));
        Assert.False(adBlocker.IsCookieBlockerEnabledForSite("https://example.com/"));
        Assert.True(adBlocker.IsProtectionDisabledForSite(siteUrl));

        adBlocker.SetProtectionDisabledForSite(siteUrl, disabled: false);

        Assert.True(adBlocker.IsAdBlockerEnabledForSite(siteUrl));
        Assert.False(adBlocker.IsProtectionDisabledForSite(siteUrl));
    }

    [Theory]
    [InlineData("mundo browser", "google", null, "https://www.google.com/search?q=mundo%20browser")]
    [InlineData("c# 13", "duckduckgo", null, "https://duckduckgo.com/?q=c%23%2013")]
    [InlineData("test", "custom", "https://search.example.org/q?term={query}", "https://search.example.org/q?term=test")]
    [InlineData("test", "custom", "https://search.example.org/q?term={0}", "https://search.example.org/q?term=test")]
    [InlineData("test", "custom", "https://search.example.org/find", "https://search.example.org/find?q=test")]
    public void SearchEngineHelper_BuildSearchUrl_FormatsQueryCorrectly(
        string query,
        string engine,
        string? customUrl,
        string expectedUrl)
    {
        string actual = SearchEngineHelper.BuildSearchUrl(query, engine, customUrl);

        Assert.Equal(expectedUrl, actual);
    }

    [Theory]
    [InlineData("BRAVE", "brave")]
    [InlineData("  DuckDuckGo ", "duckduckgo")]
    [InlineData("unknown_engine", "google")]
    [InlineData(null, "google")]
    public void SearchEngineHelper_NormalizeSearchEngine_ReturnsCanonicalKey(string? input, string expected)
    {
        Assert.Equal(expected, SearchEngineHelper.NormalizeSearchEngine(input));
    }

    [Theory]
    [InlineData("https://chromewebstore.google.com/detail/ublock-origin/cjpalhdlnbpafiamejdnhcphjbkeiagm", "cjpalhdlnbpafiamejdnhcphjbkeiagm")]
    [InlineData("https://chrome.google.com/webstore/detail/extension-name/aaaaabbbbbcccccdddddeeeeefffffgg?hl=fr", "aaaaabbbbbcccccdddddeeeeefffffgg")]
    [InlineData("https://chromewebstore.google.com/detail/invalid-id/not32chars", null)]
    [InlineData("https://example.com/detail/cjpalhdlnbpafiamejdnhcphjbkeiagm", null)]
    public void ChromeWebStoreHelper_ExtractExtensionId_ParsesValidStoreUrls(string url, string? expectedId)
    {
        Assert.Equal(expectedId, ChromeWebStoreHelper.ExtractExtensionId(url));
    }

    [Fact]
    public async Task AtomicFileHelper_WriteAndDeserializeJson_RoundTripsCorrectly()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "MundoBrowserTests_" + Guid.NewGuid().ToString("N"));
        string filePath = Path.Combine(tempDir, "session.json");

        try
        {
            var session = new SessionData
            {
                SelectedTabIndex = 1,
                IsSplitViewActive = true,
                Tabs =
                [
                    new TabSessionData { Title = "GitHub", Url = "https://github.com", ZoomFactor = 1.25 }
                ]
            };

            await AtomicFileHelper.WriteJsonAtomicAsync(filePath, session, AppJsonContext.Indented.SessionData);

            Assert.True(File.Exists(filePath));
            await using var stream = File.OpenRead(filePath);
            var loaded = await System.Text.Json.JsonSerializer.DeserializeAsync(stream, AppJsonContext.Default.SessionData);

            Assert.NotNull(loaded);
            Assert.Equal(1, loaded.SelectedTabIndex);
            Assert.True(loaded.IsSplitViewActive);
            Assert.Single(loaded.Tabs);
            Assert.Equal("https://github.com", loaded.Tabs[0].Url);
            Assert.Equal(1.25, loaded.Tabs[0].ZoomFactor);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("chrome-extension://agcalopfgbmbfgciceeneagbcjbmhopo/popup/index.html?uilocation=popout&singleActionPopout=vault_Fido2Popout_abc#/fido2?sessionId=abc", true)]
    [InlineData("chrome-extension://agcalopfgbmbfgciceeneagbcjbmhopo/notification/bar.html?add=1", true)]
    [InlineData("chrome-extension://agcalopfgbmbfgciceeneagbcjbmhopo/popup/index.html#/tabs/vault", true)]
    [InlineData("chrome-extension://cjpalhdlnbpafiamejdnhcphjbkeiagm/dashboard.html", false)]
    [InlineData("https://clients.boursobank.com/connexion/", false)]
    [InlineData("about:blank", false)]
    public void ExtensionService_IsExtensionPopupUri_DetectsPopupsCorrectly(string uri, bool expected)
    {
        var extensions = new[]
        {
            new ExtensionInfo("agcalopfgbmbfgciceeneagbcjbmhopo", "Bitwarden", true)
            {
                PopupUrl = "chrome-extension://agcalopfgbmbfgciceeneagbcjbmhopo/popup/index.html"
            }
        };

        Assert.Equal(expected, ExtensionService.IsExtensionPopupUri(uri, extensions));
    }

    [Fact]
    public void ExtensionService_EnsureExtensionCompatibilityShim_PatchesBackgroundServiceWorkerIdempotently()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "MundoBrowserExtTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            string bgPath = Path.Combine(tempDir, "background.js");
            File.WriteAllText(bgPath, "console.log('worker');");

            const string manifestJson = """
            {
              "manifest_version": 3,
              "name": "Bitwarden Test",
              "version": "1.0.0",
              "background": { "service_worker": "background.js" }
            }
            """;

            using var doc = System.Text.Json.JsonDocument.Parse(manifestJson);

            bool firstPatch = ExtensionService.EnsureExtensionCompatibilityShim(tempDir, doc.RootElement);
            bool secondPatch = ExtensionService.EnsureExtensionCompatibilityShim(tempDir, doc.RootElement);

            Assert.True(firstPatch);
            Assert.False(secondPatch);
            string patchedContent = File.ReadAllText(bgPath);
            Assert.Contains(ExtensionService.WebView2ExtensionShimMarker, patchedContent);
            Assert.EndsWith("console.log('worker');", patchedContent);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void EnsureExtensionCompatibilityShim_UpgradesLegacyV1ShimToCurrent()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "MundoBrowserTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            string bgPath = Path.Combine(tempDir, "background.js");
            File.WriteAllText(bgPath, """
                /* MUNDO_WV2_EXTENSION_SHIM_V1 */
                (function() {
                  chrome.tabs.create = patchedTabCreate;
                })();
                console.log('original-worker');
                """);

            const string manifestJson = """
            {
              "manifest_version": 3,
              "name": "Bitwarden Test",
              "version": "1.0.0",
              "background": { "service_worker": "background.js" }
            }
            """;

            using var doc = System.Text.Json.JsonDocument.Parse(manifestJson);

            bool upgraded = ExtensionService.EnsureExtensionCompatibilityShim(tempDir, doc.RootElement);

            Assert.True(upgraded);
            string patchedContent = File.ReadAllText(bgPath);
            Assert.Contains(ExtensionService.WebView2ExtensionShimMarker, patchedContent);
            Assert.DoesNotContain("/* MUNDO_WV2_EXTENSION_SHIM_V1 */", patchedContent);
            Assert.EndsWith("console.log('original-worker');", patchedContent.Trim());

            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            ExtensionService.EnsureAllInstalledExtensionsPatched(Path.Combine(appData, "MundoBrowser", "Extensions"));
            ExtensionService.EnsureAllInstalledExtensionsPatched(Path.Combine(appData, "MundoBrowser.Development", "Extensions"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    private sealed class FakeDialogService : IDialogService
    {
        public void ShowInformation(string message, string title) { }
        public void ShowError(string message, string title) { }
    }

    [Fact]
    public async Task UpdateService_CheckForUpdatesInBackground_RunsStartupAndPeriodicChecksIdempotently()
    {
        var settings = new FakeAppSettingsService();
        var dialogs = new FakeDialogService();
        int checkCount = 0;
        bool sawManualCheck = false;
        var twoChecksObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var updateService = new UpdateService(
            settings,
            dialogs,
            TimeSpan.FromMilliseconds(20),
            TimeSpan.FromMilliseconds(35),
            (isManualCheck, _) =>
            {
                if (isManualCheck)
                    sawManualCheck = true;
                if (Interlocked.Increment(ref checkCount) >= 2)
                    twoChecksObserved.TrySetResult();
                return Task.CompletedTask;
            });

        updateService.CheckForUpdatesInBackground(["--arg"]);
        updateService.CheckForUpdatesInBackground(["--arg"]);

        await twoChecksObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        updateService.Dispose();
        int countAtDispose = Volatile.Read(ref checkCount);
        await Task.Delay(80);

        Assert.False(sawManualCheck);
        Assert.True(countAtDispose >= 2);
        Assert.Equal(countAtDispose, Volatile.Read(ref checkCount));
    }

    [Fact]
    public void UpdateIconGeometry_ParsesCleanSymmetricBounds()
    {
        var geometry = System.Windows.Media.Geometry.Parse(
            "M12,3 A9,9 0 1 1 12,21 A9,9 0 1 1 12,3 Z M9,12.75 L12,15.75 L15,12.75 M12,8.25 L12,15.75");

        Assert.False(geometry.IsEmpty());
        Assert.Equal(3, geometry.Bounds.Left, 3);
        Assert.Equal(3, geometry.Bounds.Top, 3);
        Assert.Equal(18, geometry.Bounds.Width, 3);
        Assert.Equal(18, geometry.Bounds.Height, 3);
    }

    [Fact]
    public void ExtensionService_MatchesManifest_MatchesLocalizedAndCaseInsensitiveMessages()
    {
        string rootTempDir = Path.Combine(Path.GetTempPath(), "MundoBrowserExtMatchTest_" + Guid.NewGuid().ToString("N"));
        string tempDir = Path.Combine(rootTempDir, "nngceckbapebfimnlniiiahkandclblb");
        Directory.CreateDirectory(Path.Combine(tempDir, "_locales", "en"));
        Directory.CreateDirectory(Path.Combine(tempDir, "_locales", "fr"));

        try
        {
            File.WriteAllText(
                Path.Combine(tempDir, "_locales", "en", "messages.json"),
                """{ "extname": { "message": "Password Vault" } }""");
            File.WriteAllText(
                Path.Combine(tempDir, "_locales", "fr", "messages.json"),
                """{ "extname": { "message": "Coffre de mots de passe" } }""");

            const string manifestJson = """
            {
              "manifest_version": 3,
              "name": "__MSG_extName__",
              "default_locale": "en",
              "version": "1.0.0"
            }
            """;

            using var doc = System.Text.Json.JsonDocument.Parse(manifestJson);

            Assert.True(ExtensionService.MatchesManifest(tempDir, doc.RootElement, "agcalopfgbmbfgciceeneagbcjbmhopo", "Coffre de mots de passe"));
            Assert.True(ExtensionService.MatchesManifest(tempDir, doc.RootElement, "agcalopfgbmbfgciceeneagbcjbmhopo", "Password Vault"));
            Assert.True(ExtensionService.MatchesManifest(tempDir, doc.RootElement, "nngceckbapebfimnlniiiahkandclblb", "Unrelated Name"));
            Assert.False(ExtensionService.MatchesManifest(tempDir, doc.RootElement, "agcalopfgbmbfgciceeneagbcjbmhopo", "Other Extension"));
        }
        finally
        {
            if (Directory.Exists(rootTempDir))
                Directory.Delete(rootTempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExtensionBridge_ServesStateAndTracksPerTabAndGlobalBadges()
    {
        using var bridge = new ExtensionBridge();
        bridge.Start();
        Assert.True(bridge.IsRunning);
        Assert.True(bridge.Port > 0);

        bridge.UpdateActiveTab(
            activeTabKey: 1,
            activeUrl: "https://github.com/login",
            activeTitle: "Sign in to GitHub",
            openTabs:
            [
                new BridgeTabSnapshot(1, "https://github.com/login", "Sign in to GitHub", true),
                new BridgeTabSnapshot(2, "https://example.org/", "Example", false)
            ]);

        using var http = new System.Net.Http.HttpClient();
        // Unauthorized without token
        var unauth = await http.GetAsync($"http://127.0.0.1:{bridge.Port}/state");
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, unauth.StatusCode);

        // Authorized state query
        using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, $"http://127.0.0.1:{bridge.Port}/state");
        req.Headers.Add("X-Mundo-Token", bridge.Token);
        req.Headers.Add("Origin", "chrome-extension://nngceckbapebfimnlniiiahkandclblb");
        var resp = await http.SendAsync(req);
        Assert.Equal(System.Net.HttpStatusCode.OK, resp.StatusCode);
        var stateJson = await resp.Content.ReadAsStringAsync();
        Assert.Contains("https://github.com/login", stateJson);

        // Post global badge color (like Wappalyzer) + per-tab badge text (like Bitwarden / Wappalyzer)
        async Task PostAction(object payload)
        {
            using var post = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, $"http://127.0.0.1:{bridge.Port}/action");
            post.Headers.Add("X-Mundo-Token", bridge.Token);
            post.Headers.Add("Origin", "chrome-extension://nngceckbapebfimnlniiiahkandclblb");
            post.Content = new System.Net.Http.StringContent(
                System.Text.Json.JsonSerializer.Serialize(payload),
                System.Text.Encoding.UTF8,
                "application/json");
            var r = await http.SendAsync(post);
            Assert.Equal(System.Net.HttpStatusCode.OK, r.StatusCode);
        }

        await PostAction(new { extId = "ext1", kind = "badgeBackgroundColor", color = "#6B39BD" });
        await PostAction(new { extId = "ext1", kind = "badgeText", tabKey = 1, tabId = 101, text = "3" });
        await PostAction(new { extId = "ext1", kind = "badgeText", tabId = 202, tabUrl = "https://example.org/", text = "9" });

        var tab1Badge = bridge.GetEffectiveBadgeState("ext1", 1);
        Assert.Equal("3", tab1Badge.Text);
        Assert.Equal("#6B39BD", tab1Badge.BackgroundColor);

        var tab2Badge = bridge.GetEffectiveBadgeState("ext1", 2);
        Assert.Equal("9", tab2Badge.Text);
        Assert.Equal("#6B39BD", tab2Badge.BackgroundColor);

        // ClearTabBadges on cross-host navigation clears badge text while preserving Chromium tabId -> hostTabKey mapping
        bridge.ClearTabBadges(1);
        bridge.UpdateTabNavigatingUrl(1, "https://accounts.google.com/signin");
        var clearedTab1 = bridge.GetEffectiveBadgeState("ext1", 1);
        Assert.Equal(string.Empty, clearedTab1.Text);
        Assert.Equal("#6B39BD", clearedTab1.BackgroundColor);

        // Subsequent badge update using only Chromium tabId (101) still resolves to tab 1 (Bitwarden onUpdated flow)
        await PostAction(new { extId = "ext1", kind = "badgeText", tabId = 101, text = "4" });
        Assert.Equal("4", bridge.GetEffectiveBadgeState("ext1", 1).Text);

        // Full ClearTabState on tab close clears both badge and tabId mapping
        bridge.ClearTabState(1);
        Assert.Equal(string.Empty, bridge.GetEffectiveBadgeState("ext1", 1).Text);
    }

    [Fact]
    public void ExtensionInfo_ParseBadgeBrush_ParsesHexAndFallsBackSafely()
    {
        var hexBrush = Assert.IsType<System.Windows.Media.SolidColorBrush>(
            ExtensionInfo.ParseBadgeBrush("#6B39BD", isForeground: false));
        Assert.Equal(System.Windows.Media.Color.FromRgb(0x6B, 0x39, 0xBD), hexBrush.Color);

        var fallbackBrush = Assert.IsType<System.Windows.Media.SolidColorBrush>(
            ExtensionInfo.ParseBadgeBrush("not-a-color", isForeground: true));
        Assert.Equal(System.Windows.Media.Colors.White, fallbackBrush.Color);
    }

    [Fact]
    public async Task HistoryManager_PersistsRecoversBackupUpdatesTitleAndRemovesEntries()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "MundoHistoryTest_" + Guid.NewGuid().ToString("N"));
        string historyPath = Path.Combine(tempDir, "history.json");
        Directory.CreateDirectory(tempDir);

        try
        {
            using (var manager = new HistoryManager(historyPath))
            {
                manager.AddEntry("https://github.com/PLRpower/mundo-browser", "GitHub");
                manager.AddEntry("https://github.com/PLRpower/mundo-browser/", "Mundo Browser Repo");
                manager.AddEntry("https://example.org/docs", "");
                manager.AddEntry("about:blank", "Blank");
                manager.AddEntry("https://internals.mundobrowser/settings.html", "Settings");
                manager.UpdateTitle("https://example.org/docs", "Example Docs");
                await manager.FlushAsync();

                // Trigger a second flush so history.json.bak is created from the valid primary file
                manager.AddEntry("https://learn.microsoft.com/en-us/", "Microsoft Learn");
                await manager.FlushAsync();
            }

            Assert.True(File.Exists(historyPath));
            Assert.True(File.Exists(historyPath + ".bak"));

            // Reload from primary file
            using (var reloaded = new HistoryManager(historyPath))
            {
                var gh = reloaded.SearchHistory("github.com");
                Assert.Single(gh);
                Assert.Equal(2, gh[0].VisitCount);
                Assert.Equal("Mundo Browser Repo", gh[0].Title);
                Assert.True(gh[0].IsRemovable);

                var docs = reloaded.SearchHistory("Example Docs");
                Assert.Single(docs);
                Assert.Equal("https://example.org/docs", docs[0].Url);

                // Internal URLs were filtered out
                Assert.Empty(reloaded.SearchHistory("internals.mundobrowser"));
                Assert.Empty(reloaded.SearchHistory("about:blank"));

                // Manual deletion persists across reload
                Assert.True(reloaded.RemoveEntry("https://example.org/docs/"));
                await reloaded.FlushAsync();
            }

            using (var afterRemove = new HistoryManager(historyPath))
            {
                Assert.Empty(afterRemove.SearchHistory("example.org"));
            }

            // Simulate corrupted primary file -> should recover from .bak automatically
            File.WriteAllText(historyPath, "{ corrupted json");
            using (var recovered = new HistoryManager(historyPath))
            {
                Assert.Single(recovered.SearchHistory("github.com"));
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void PinnedTabBorderBrushConverter_MapsGmailLikeZonesToMatchingBorderRegions()
    {
        const int size = 24;
        var pixels = new byte[size * size * 4];

        static void FillRect(byte[] buffer, int w, int x0, int y0, int x1, int y1, byte r, byte g, byte b)
        {
            for (int y = y0; y < y1; y++)
            {
                for (int x = x0; x < x1; x++)
                {
                    int offset = (y * w + x) * 4;
                    buffer[offset] = b;
                    buffer[offset + 1] = g;
                    buffer[offset + 2] = r;
                    buffer[offset + 3] = 255;
                }
            }
        }

        // Gmail-like M layout:
        // Left leg + center V = red, top-right = yellow, mid-right = green, bottom-right = blue
        FillRect(pixels, size, 2, 3, 7, 21, 240, 68, 62);
        FillRect(pixels, size, 7, 6, 17, 13, 236, 72, 62);
        FillRect(pixels, size, 17, 3, 22, 9, 251, 188, 4);
        FillRect(pixels, size, 17, 9, 22, 15, 52, 168, 83);
        FillRect(pixels, size, 17, 15, 22, 21, 66, 133, 244);

        var texture = PinnedTabBorderBrushConverter.BuildSpatialTextureFromBgra32(pixels, size, size);
        Assert.NotNull(texture);

        static (byte R, byte G, byte B) Sample(byte[] tex, int x, int y)
        {
            int offset = (y * PinnedTabBorderBrushConverter.TextureWidth + x) * 4;
            return (tex[offset + 2], tex[offset + 1], tex[offset]);
        }

        int maxX = PinnedTabBorderBrushConverter.TextureWidth - 1;
        int maxY = PinnedTabBorderBrushConverter.TextureHeight - 1;

        // Left, top-left, bottom-left, top-center should be red-dominant
        var topLeft = Sample(texture, 0, 0);
        var midLeft = Sample(texture, 0, maxY / 2);
        var bottomLeft = Sample(texture, 0, maxY);
        var topCenter = Sample(texture, maxX / 2, 0);
        Assert.True(topLeft.R > topLeft.G + 80 && topLeft.R > topLeft.B + 80);
        Assert.True(midLeft.R > midLeft.G + 80 && midLeft.R > midLeft.B + 80);
        Assert.True(bottomLeft.R > bottomLeft.G + 80 && bottomLeft.R > bottomLeft.B + 80);
        Assert.True(topCenter.R > topCenter.G + 60 && topCenter.R > topCenter.B + 60);

        // Top-right should be yellow (high R and G, low B)
        var topRight = Sample(texture, maxX, 0);
        Assert.True(topRight.R > 180 && topRight.G > 140 && topRight.B < 90);

        // Mid-right should be green-dominant
        var midRight = Sample(texture, maxX, maxY / 2);
        Assert.True(midRight.G > midRight.R && midRight.G > midRight.B);

        // Bottom-right should be blue-dominant
        var bottomRight = Sample(texture, maxX, maxY);
        Assert.True(bottomRight.B > bottomRight.R + 60 && bottomRight.B > bottomRight.G);
    }

    [Fact]
    public void PinnedTabBorderBrushConverter_IgnoresWhiteBackgroundAndAlignsTwoColorZones()
    {
        const int size = 24;
        var pixels = new byte[size * size * 4];

        // Fill entire icon with opaque white background
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 255;
            pixels[i + 1] = 255;
            pixels[i + 2] = 255;
            pixels[i + 3] = 255;
        }

        // Centered colored logo: left half blue, right half orange
        for (int y = 6; y < 18; y++)
        {
            for (int x = 6; x < 12; x++)
            {
                int offset = (y * size + x) * 4;
                pixels[offset] = 244;
                pixels[offset + 1] = 133;
                pixels[offset + 2] = 40;
            }

            for (int x = 12; x < 18; x++)
            {
                int offset = (y * size + x) * 4;
                pixels[offset] = 10;
                pixels[offset + 1] = 130;
                pixels[offset + 2] = 255;
            }
        }

        var texture = PinnedTabBorderBrushConverter.BuildSpatialTextureFromBgra32(pixels, size, size);
        Assert.NotNull(texture);

        int maxX = PinnedTabBorderBrushConverter.TextureWidth - 1;
        int midY = PinnedTabBorderBrushConverter.TextureHeight / 2;
        int leftOffset = (midY * PinnedTabBorderBrushConverter.TextureWidth + 0) * 4;
        int rightOffset = (midY * PinnedTabBorderBrushConverter.TextureWidth + maxX) * 4;

        // Left border edge is blue; right border edge is orange
        Assert.True(texture[leftOffset] > texture[leftOffset + 2] + 100);
        Assert.True(texture[rightOffset + 2] > texture[rightOffset] + 150);
    }

    [Fact]
    public void PinnedTabBorderBrushConverter_GoogleFallbackColorsAlignWithGoogleGZones()
    {
        var fallbackColors = PinnedTabBorderBrushConverter.GetFallbackColors("https://www.google.com/search?q=mundo");
        var texture = PinnedTabBorderBrushConverter.BuildSpatialTextureFromPositionedColors(fallbackColors);

        static (byte R, byte G, byte B) Sample(byte[] tex, int x, int y)
        {
            int offset = (y * PinnedTabBorderBrushConverter.TextureWidth + x) * 4;
            return (tex[offset + 2], tex[offset + 1], tex[offset]);
        }

        int maxX = PinnedTabBorderBrushConverter.TextureWidth - 1;
        int maxY = PinnedTabBorderBrushConverter.TextureHeight - 1;

        var top = Sample(texture, maxX / 2, 0);
        var left = Sample(texture, 0, maxY / 2);
        var bottom = Sample(texture, maxX / 2, maxY);
        var right = Sample(texture, maxX, maxY / 2);

        Assert.True(top.R > top.G + 80 && top.R > top.B + 80);       // Red top
        Assert.True(left.R > 180 && left.G > 140 && left.B < 90);    // Yellow left
        Assert.True(bottom.G > bottom.R + 40 && bottom.G > bottom.B); // Green bottom
        Assert.True(right.B > right.R + 80 && right.B > right.G + 40); // Blue right
    }

    [Fact]
    public void PinnedTabBorderBrushConverter_EmptyTransparentIconReturnsNull()
    {
        var emptyPixels = new byte[16 * 16 * 4];
        Assert.Null(PinnedTabBorderBrushConverter.BuildSpatialTextureFromBgra32(emptyPixels, 16, 16));
    }

    private sealed class FakeDispatcherService : IDispatcherService
    {
        public void BeginInvoke(Action action) => action();
        public void Invoke(Action action) => action();
        public Task InvokeAsync(Action action) { action(); return Task.CompletedTask; }
        public Task<T?> InvokeAsync<T>(Func<T> callback) => Task.FromResult<T?>(callback());
        public bool CheckAccess() => true;
    }

    private sealed class FakeHistoryManager : IHistoryManager
    {
        public void AddEntry(string url, string title = "") { }
        public void UpdateTitle(string url, string title) { }
        public bool RemoveEntry(string url) => false;
        public List<HistoryEntry> SearchHistory(string query, int maxResults = 10) => [];
        public Task FlushAsync() => Task.CompletedTask;
        public void ClearHistory() { }
    }

    private sealed class FakeSessionManager : ISessionManager
    {
        public Task SaveSessionAsync(SessionData sessionData) => Task.CompletedTask;
        public SessionData? LoadSession() => null;
    }

    private sealed class FakeFaviconService : IFaviconService
    {
        public string? GetAbsoluteFaviconPath(string relativePath) => null;
        public string? GetFaviconUrlForPage(string pageUrl) => null;
        public string? GetCachedFaviconUrlForPage(string pageUrl) => null;
        public Task ResolveFaviconAsync(Microsoft.Web.WebView2.Wpf.WebView2 wv, ViewModels.TabViewModel tab, bool forceReload = false) => Task.CompletedTask;
    }

    private sealed class FakeUpdateService : IUpdateService
    {
        public bool IsUpdateAvailable => false;
        public bool IsDownloading => false;
        public bool IsUpdateReady => false;
        public double DownloadProgress => 0;
        public string? NewVersionText => null;
#pragma warning disable CS0067
        public event EventHandler? UpdateStatusChanged;
#pragma warning restore CS0067
        public void CheckForUpdatesInBackground(string[]? args) { }
        public Task CheckForUpdatesManualAsync() => Task.CompletedTask;
        public void ApplyUpdateAndRestart() { }
    }

    private sealed class FakeWebViewService : IWebViewService
    {
        public Microsoft.Web.WebView2.Wpf.WebView2? ActiveWebView => null;
        public Microsoft.Web.WebView2.Core.CoreWebView2Environment? WebViewEnvironment => null;
        public bool EcoModeEnabled { get; set; }
        public int EcoModeMinutes { get; set; } = 10;
        public bool HasActiveDownloads => false;
        public int ActiveDownloadCount => 0;
#pragma warning disable CS0067
        public event Action? ActiveDownloadsChanged;
        public event Action? BrowserProcessExited;
#pragma warning restore CS0067
        public Task InitializeAsync(System.Windows.Controls.Panel container) => Task.CompletedTask;
        public Task<Microsoft.Web.WebView2.Wpf.WebView2> GetOrCreateWebViewAsync(ViewModels.TabViewModel tab, Action<Microsoft.Web.WebView2.Wpf.WebView2> setupEvents) => throw new NotImplementedException();
        public Task SwitchToTabAsync(ViewModels.TabViewModel tab, Microsoft.Web.WebView2.Wpf.WebView2 webView) => Task.CompletedTask;
        public Task UpdateSplitViewLayoutAsync(bool isSplit, ViewModels.TabViewModel? primaryTab, ViewModels.TabViewModel? secondaryTab, ViewModels.TabViewModel? activeTab, System.Windows.Controls.Panel? primaryHost, System.Windows.Controls.Panel? secondaryHost) => Task.CompletedTask;
        public void RemoveTab(ViewModels.TabViewModel tab) { }
        public Microsoft.Web.WebView2.Wpf.WebView2? GetWebViewForTab(ViewModels.TabViewModel tab) => null;
        public Microsoft.Web.WebView2.Wpf.WebView2? GetAnyActiveWebView() => null;
        public IReadOnlyList<Microsoft.Web.WebView2.Wpf.WebView2> GetAllWebViews() => [];
        public void RegisterActiveDownload(Microsoft.Web.WebView2.Wpf.WebView2 webView, Microsoft.Web.WebView2.Core.CoreWebView2DownloadOperation download) { }
        public void OpenDownloadDialog() { }
        public Task<Microsoft.Web.WebView2.Wpf.WebView2?> OpenDevToolsForTabAsync(ViewModels.TabViewModel tab) => Task.FromResult<Microsoft.Web.WebView2.Wpf.WebView2?>(null);
        public Task ToggleDevToolsForTabAsync(ViewModels.TabViewModel tab) => Task.CompletedTask;
        public Task RefreshAdBlockerAsync(Microsoft.Web.WebView2.Wpf.WebView2? targetWebView = null) => Task.CompletedTask;
        public Task ConfigurePopupWebViewAsync(Microsoft.Web.WebView2.Wpf.WebView2 popupWebView, string? initialUrl) => Task.CompletedTask;
    }

    private static ViewModels.MainViewModel CreateTestMainViewModel(FakeAppSettingsService settings)
    {
        return new ViewModels.MainViewModel(
            settings,
            new FakeHistoryManager(),
            new FakeSessionManager(),
            new FakeFaviconService(),
            new AdBlockerService(settings),
            new FakeUpdateService(),
            new FakeWebViewService(),
            new FakeDispatcherService());
    }

    [Fact]
    public void MainViewModel_ExtensionsFolder_PacksPinsPersistsAggregatesBadgesAndCleansUpOnUninstall()
    {
        var settings = new FakeAppSettingsService();
        settings.Current.FolderExtensionIds = ["store-ext-2"];

        var vm = CreateTestMainViewModel(settings);
        var ext1 = new ExtensionInfo("runtime-1", "Bitwarden", true, "store-ext-1");
        var ext2 = new ExtensionInfo("runtime-2", "Wappalyzer", true, "store-ext-2");
        var ext3 = new ExtensionInfo("runtime-3", "Dark Reader", true, "store-ext-3");

        vm.SetInstalledExtensions([ext1, ext2, ext3]);

        // Persisted folder membership restored on load
        Assert.True(vm.HasInstalledExtensions);
        Assert.Equal(2, vm.PinnedExtensions.Count);
        Assert.Single(vm.FolderExtensions);
        Assert.Same(ext2, vm.FolderExtensions[0]);
        Assert.True(ext2.IsInExtensionsFolder);
        Assert.False(ext1.IsInExtensionsFolder);
        Assert.Equal("Dossier d'extensions (1)", vm.ExtensionsFolderToolTip);

        // Badge inside folder lights up folder indicator
        ext2.BadgeText = "9";
        ext2.BadgeBackgroundBrush = ExtensionInfo.ParseBadgeBrush("#6B39BD", isForeground: false);
        vm.RefreshExtensionFolderBadgeState();
        Assert.True(vm.HasFolderActiveBadge);

        // Move another extension into folder
        Assert.True(vm.SetExtensionInFolder("runtime-1", inFolder: true));
        Assert.Equal(2, vm.FolderExtensions.Count);
        Assert.Single(vm.PinnedExtensions);
        Assert.Contains("store-ext-1", settings.Current.FolderExtensionIds);
        Assert.Contains("store-ext-2", settings.Current.FolderExtensionIds);

        // Pack all extensions into folder
        vm.MoveAllExtensionsToFolder();
        Assert.Empty(vm.PinnedExtensions);
        Assert.Equal(3, vm.FolderExtensions.Count);
        Assert.False(vm.HasPinnedExtensions);

        // Uninstall removes extension from folder and persisted settings
        var removed = vm.RemoveInstalledExtension("runtime-2");
        Assert.Same(ext2, removed);
        Assert.Equal(2, vm.FolderExtensions.Count);
        Assert.DoesNotContain("store-ext-2", settings.Current.FolderExtensionIds);
        Assert.False(vm.HasFolderActiveBadge);

        // Pin all extensions back to topbar
        vm.PinAllExtensionsToTopBar();
        Assert.Empty(vm.FolderExtensions);
        Assert.Equal(2, vm.PinnedExtensions.Count);
        Assert.False(vm.HasFolderExtensions);
        Assert.Empty(settings.Current.FolderExtensionIds);
    }

    [Fact]
    public void AppSettings_FolderExtensionIds_RoundTripsWithAppJsonContext()
    {
        var original = new AppSettings
        {
            FolderExtensionIds = ["nngceckbapebfimnlniiiahkandclblb", "cjpalhdlnbpafiamejdnhcphjbkeiagm"]
        };

        string json = System.Text.Json.JsonSerializer.Serialize(original, AppJsonContext.Indented.AppSettings);
        var loaded = System.Text.Json.JsonSerializer.Deserialize(json, AppJsonContext.Default.AppSettings);

        Assert.NotNull(loaded);
        Assert.Equal(2, loaded.FolderExtensionIds.Count);
        Assert.Contains("nngceckbapebfimnlniiiahkandclblb", loaded.FolderExtensionIds);
        Assert.Contains("cjpalhdlnbpafiamejdnhcphjbkeiagm", loaded.FolderExtensionIds);
    }

    [Fact]
    public void ExtensionPinGeometry_ParsesCleanBounds()
    {
        var geometry = System.Windows.Media.Geometry.Parse(
            "M12,17 L12,22 M5,17 L19,17 L19,16 C19,14.343 17.657,13 16,13 L15.5,13 L15,7 L17,5 L17,3 L7,3 L7,5 L9,7 L8.5,13 L8,13 C6.343,13 5,14.343 5,16 Z");

        Assert.False(geometry.IsEmpty());
        Assert.Equal(5, geometry.Bounds.Left, 3);
        Assert.Equal(3, geometry.Bounds.Top, 3);
        Assert.Equal(14, geometry.Bounds.Width, 3);
        Assert.Equal(19, geometry.Bounds.Height, 3);
    }
}




