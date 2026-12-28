using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MundoBrowser.Models;

namespace MundoBrowser.ViewModels
{
    public partial class MainViewModel
    {
        // ════════════════════════════════════════════════════════════════
        // TopBar Extensions Folder State & Commands
        // ════════════════════════════════════════════════════════════════

        [ObservableProperty]
        private ObservableCollection<ExtensionInfo> _pinnedExtensions = [];

        [ObservableProperty]
        private ObservableCollection<ExtensionInfo> _folderExtensions = [];

        [ObservableProperty]
        private bool _hasFolderActiveBadge;

        [ObservableProperty]
        private System.Windows.Media.Brush _folderBadgeBrush = ExtensionInfo.ParseBadgeBrush(null, isForeground: false);

        public bool HasInstalledExtensions => InstalledExtensions.Count > 0;
        public bool HasPinnedExtensions => PinnedExtensions.Count > 0;
        public bool HasFolderExtensions => FolderExtensions.Count > 0;
        public int FolderExtensionsCount => FolderExtensions.Count;

        public string ExtensionsFolderToolTip =>
            FolderExtensions.Count > 0
                ? $"Dossier d'extensions ({FolderExtensions.Count})"
                : "Dossier d'extensions";

        public void SetInstalledExtensions(IEnumerable<ExtensionInfo> extensions)
        {
            var folderIds = new HashSet<string>(
                _appSettingsService.Current.FolderExtensionIds ?? [],
                StringComparer.OrdinalIgnoreCase);

            InstalledExtensions.Clear();
            foreach (var ext in extensions)
            {
                ext.IsInExtensionsFolder = IsExtensionInFolderSet(ext, folderIds);
                InstalledExtensions.Add(ext);
            }

            RebuildExtensionCollections();
        }

        public ExtensionInfo? RemoveInstalledExtension(string extensionId)
        {
            if (string.IsNullOrWhiteSpace(extensionId))
                return null;

            var ext = InstalledExtensions.FirstOrDefault(x => x.MatchesIdentifier(extensionId));
            if (ext != null)
            {
                InstalledExtensions.Remove(ext);
            }

            _appSettingsService.Update(settings =>
            {
                settings.FolderExtensionIds ??= [];
                settings.FolderExtensionIds.RemoveAll(savedId =>
                    savedId.Equals(extensionId, StringComparison.OrdinalIgnoreCase)
                    || (ext != null && ext.MatchesIdentifier(savedId)));
            });

            RebuildExtensionCollections();
            return ext;
        }

        public bool SetExtensionInFolder(string extensionId, bool inFolder)
        {
            if (string.IsNullOrWhiteSpace(extensionId))
                return false;

            var ext = InstalledExtensions.FirstOrDefault(x => x.MatchesIdentifier(extensionId));
            return ext != null && SetExtensionInFolder(ext, inFolder);
        }

        public bool SetExtensionInFolder(ExtensionInfo extension, bool inFolder)
        {
            if (extension == null || extension.IsInExtensionsFolder == inFolder)
                return false;

            extension.IsInExtensionsFolder = inFolder;
            PersistExtensionFolderIds();
            RebuildExtensionCollections();
            return true;
        }

        [RelayCommand]
        private void ToggleExtensionInFolder(ExtensionInfo? extension)
        {
            if (extension == null)
                return;

            SetExtensionInFolder(extension, !extension.IsInExtensionsFolder);
        }

        [RelayCommand(CanExecute = nameof(HasPinnedExtensions))]
        public void MoveAllExtensionsToFolder()
        {
            bool changed = false;
            foreach (var ext in InstalledExtensions)
            {
                if (!ext.IsInExtensionsFolder)
                {
                    ext.IsInExtensionsFolder = true;
                    changed = true;
                }
            }

            if (!changed)
                return;

            PersistExtensionFolderIds();
            RebuildExtensionCollections();
        }

        [RelayCommand(CanExecute = nameof(HasFolderExtensions))]
        public void PinAllExtensionsToTopBar()
        {
            bool changed = false;
            foreach (var ext in InstalledExtensions)
            {
                if (ext.IsInExtensionsFolder)
                {
                    ext.IsInExtensionsFolder = false;
                    changed = true;
                }
            }

            if (!changed)
                return;

            PersistExtensionFolderIds();
            RebuildExtensionCollections();
        }

        public void RefreshExtensionFolderBadgeState()
        {
            var badgedExtension = FolderExtensions.FirstOrDefault(ext => ext.HasBadge);
            HasFolderActiveBadge = badgedExtension != null;
            FolderBadgeBrush = badgedExtension?.BadgeBackgroundBrush
                ?? ExtensionInfo.ParseBadgeBrush(null, isForeground: false);
        }

        private void SyncExtensionsFolderFromSettings(AppSettings settings)
        {
            if (InstalledExtensions.Count == 0)
                return;

            var folderIds = new HashSet<string>(
                settings.FolderExtensionIds ?? [],
                StringComparer.OrdinalIgnoreCase);

            bool changed = false;
            foreach (var ext in InstalledExtensions)
            {
                bool shouldBeInFolder = IsExtensionInFolderSet(ext, folderIds);
                if (ext.IsInExtensionsFolder != shouldBeInFolder)
                {
                    ext.IsInExtensionsFolder = shouldBeInFolder;
                    changed = true;
                }
            }

            if (changed)
            {
                RebuildExtensionCollections();
            }
        }

        private void PersistExtensionFolderIds()
        {
            var installed = InstalledExtensions.ToList();
            _appSettingsService.Update(settings =>
            {
                var updated = new List<string>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                // Keep any folder entries for extensions not currently loaded (if any),
                // while removing stale duplicates of currently loaded extensions.
                foreach (var savedId in settings.FolderExtensionIds ?? [])
                {
                    if (string.IsNullOrWhiteSpace(savedId))
                        continue;

                    if (installed.Any(ext => ext.MatchesIdentifier(savedId)))
                        continue;

                    if (seen.Add(savedId))
                        updated.Add(savedId);
                }

                foreach (var ext in installed)
                {
                    if (!ext.IsInExtensionsFolder)
                        continue;

                    var key = ext.GetPersistenceKey();
                    if (!string.IsNullOrWhiteSpace(key) && seen.Add(key))
                        updated.Add(key);
                }

                settings.FolderExtensionIds = updated;
            });
        }

        private void RebuildExtensionCollections()
        {
            var desiredPinned = new List<ExtensionInfo>(InstalledExtensions.Count);
            var desiredFolder = new List<ExtensionInfo>(InstalledExtensions.Count);

            foreach (var ext in InstalledExtensions)
            {
                if (ext.IsInExtensionsFolder)
                    desiredFolder.Add(ext);
                else
                    desiredPinned.Add(ext);
            }

            SyncExtensionCollection(PinnedExtensions, desiredPinned);
            SyncExtensionCollection(FolderExtensions, desiredFolder);

            OnPropertyChanged(nameof(HasInstalledExtensions));
            OnPropertyChanged(nameof(HasPinnedExtensions));
            OnPropertyChanged(nameof(HasFolderExtensions));
            OnPropertyChanged(nameof(FolderExtensionsCount));
            OnPropertyChanged(nameof(ExtensionsFolderToolTip));
            MoveAllExtensionsToFolderCommand.NotifyCanExecuteChanged();
            PinAllExtensionsToTopBarCommand.NotifyCanExecuteChanged();
            RefreshExtensionFolderBadgeState();
        }

        private static void SyncExtensionCollection(
            ObservableCollection<ExtensionInfo> target,
            IReadOnlyList<ExtensionInfo> desired)
        {
            for (int i = target.Count - 1; i >= 0; i--)
            {
                if (!desired.Contains(target[i]))
                    target.RemoveAt(i);
            }

            for (int i = 0; i < desired.Count; i++)
            {
                var item = desired[i];
                int existingIndex = target.IndexOf(item);
                if (existingIndex < 0)
                {
                    target.Insert(i, item);
                }
                else if (existingIndex != i)
                {
                    target.Move(existingIndex, i);
                }
            }
        }

        private static bool IsExtensionInFolderSet(ExtensionInfo extension, HashSet<string> folderIds)
        {
            return folderIds.Contains(extension.Id)
                   || (!string.IsNullOrWhiteSpace(extension.StoreId) && folderIds.Contains(extension.StoreId));
        }
    }
}
