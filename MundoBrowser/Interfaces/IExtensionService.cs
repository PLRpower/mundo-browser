using Microsoft.Web.WebView2.Core;
using MundoBrowser.Models;
using MundoBrowser.Services;

namespace MundoBrowser.Interfaces
{
    /// <summary>
    /// Manages browser extensions, including downloading and loading them into the WebView2 environment.
    /// </summary>
    public interface IExtensionService
    {
        /// <summary>
        /// Fired when an extension updates its toolbar badge, title, or icon, or when active tab badge state changes.
        /// Parameter is the extension ID if scoped to a single extension, or null to refresh all extensions.
        /// </summary>
        event Action<string?>? ActionStateChanged;

        /// <summary>
        /// Starts the extension loopback bridge and patches/configures all installed extensions on disk
        /// before the WebView2 environment initializes.
        /// </summary>
        void PrepareInstalledExtensions();

        /// <summary>
        /// Synchronizes the host's currently active tab and open tab list with connected extensions.
        /// </summary>
        void UpdateActiveTab(int? activeTabKey, string? activeUrl, string? activeTitle, IReadOnlyList<BridgeTabSnapshot> openTabs);

        /// <summary>
        /// Clears per-tab extension badge/icon/title when navigating to another host, while keeping tab ID mapping intact.
        /// </summary>
        void ClearTabBadges(int tabKey);

        /// <summary>
        /// Updates the navigating URL of a tab immediately on NavigationStarting before commit/completion.
        /// </summary>
        void UpdateTabNavigatingUrl(int tabKey, string navigatingUrl);

        /// <summary>
        /// Clears all per-tab extension state and tab ID mappings when a tab closes.
        /// </summary>
        void ClearTabState(int tabKey);

        /// <summary>
        /// Dispatches chrome.action.onClicked for extensions without a default popup.
        /// </summary>
        void NotifyActionClicked(string extensionId);

        /// <summary>
        /// Returns the effective toolbar badge/title/icon state for an extension on the given active tab.
        /// </summary>
        ExtensionBadgeSnapshot GetEffectiveBadgeState(string extensionId, int? activeTabKey);

        /// <summary>
        /// Returns a synchronous JS bootstrap snippet injecting bridge credentials and active tab state into extension popups.
        /// </summary>
        string GetPopupBootstrapScript();

        /// <summary>
        /// Loads installed extensions into the specified WebView2 environment.
        /// </summary>
        Task<List<ExtensionInfo>> LoadExtensionsAsync(CoreWebView2Profile profile);

        /// <summary>
        /// Downloads and installs an extension from a Chrome Web Store ID.
        /// </summary>
        Task<ExtensionInfo> InstallExtensionAsync(string extensionId, CoreWebView2Profile profile);

        /// <summary>
        /// Uninstalls an extension and deletes its downloaded files.
        /// </summary>
        Task RemoveExtensionAsync(string extensionId, CoreWebView2Profile profile);

        /// <summary>
        /// Uninstalls an extension by ExtensionInfo and deletes its downloaded files.
        /// </summary>
        Task RemoveExtensionAsync(ExtensionInfo info, CoreWebView2Profile profile);
    }
}
