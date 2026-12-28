using CommunityToolkit.Mvvm.ComponentModel;
using System.Windows.Media;

namespace MundoBrowser.Models
{
    /// <summary>
    /// Represents an installed browser extension
    /// </summary>
    public partial class ExtensionInfo : ObservableObject
    {
        private static readonly SolidColorBrush DefaultBadgeBackgroundBrush = CreateFrozenBrush(0x29, 0x4E, 0x5F);
        private static readonly SolidColorBrush DefaultBadgeForegroundBrush = CreateFrozenBrush(0xFF, 0xFF, 0xFF);

        private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        [ObservableProperty]
        private string _id = string.Empty;

        [ObservableProperty]
        private string? _storeId;

        [ObservableProperty]
        private string? _folderPath;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(ToolTipText))]
        private string _name = string.Empty;

        [ObservableProperty]
        private bool _isEnabled = true;

        [ObservableProperty]
        private string? _iconPath;

        [ObservableProperty]
        private ImageSource? _iconSource;

        public ImageSource? DefaultIconSource { get; set; }

        [ObservableProperty]
        private string? _popupUrl;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(HasBadge))]
        private string _badgeText = string.Empty;

        public bool HasBadge => !string.IsNullOrEmpty(BadgeText);

        [ObservableProperty]
        private System.Windows.Media.Brush _badgeBackgroundBrush = DefaultBadgeBackgroundBrush;

        [ObservableProperty]
        private System.Windows.Media.Brush _badgeForegroundBrush = DefaultBadgeForegroundBrush;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(ToolTipText))]
        private string? _dynamicTitle;

        [ObservableProperty]
        private bool _isInExtensionsFolder;

        public string ToolTipText => string.IsNullOrWhiteSpace(DynamicTitle) ? Name : DynamicTitle;

        public ExtensionInfo(string id, string name, bool isEnabled, string? storeId = null, string? folderPath = null)
        {
            Id = id;
            Name = name;
            IsEnabled = isEnabled;
            StoreId = storeId;
            FolderPath = folderPath;
        }

        public string GetPersistenceKey() => !string.IsNullOrWhiteSpace(StoreId) ? StoreId : Id;

        public bool MatchesIdentifier(string? identifier)
        {
            if (string.IsNullOrWhiteSpace(identifier))
                return false;

            return Id.Equals(identifier, StringComparison.OrdinalIgnoreCase)
                   || (!string.IsNullOrWhiteSpace(StoreId)
                       && StoreId.Equals(identifier, StringComparison.OrdinalIgnoreCase));
        }

        public static System.Windows.Media.Brush ParseBadgeBrush(string? colorText, bool isForeground)
        {
            var fallback = isForeground ? DefaultBadgeForegroundBrush : DefaultBadgeBackgroundBrush;
            if (string.IsNullOrWhiteSpace(colorText))
                return fallback;

            try
            {
                if (System.Windows.Media.ColorConverter.ConvertFromString(colorText.Trim()) is System.Windows.Media.Color color)
                {
                    var brush = new SolidColorBrush(color);
                    brush.Freeze();
                    return brush;
                }
            }
            catch
            {
                // Fall back to default badge color on invalid CSS color string
            }

            return fallback;
        }
    }
}
