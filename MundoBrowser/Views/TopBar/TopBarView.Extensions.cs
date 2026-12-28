using System.Windows;
using System.Windows.Input;
using MundoBrowser.Models;
using MundoBrowser.ViewModels;
using Button = System.Windows.Controls.Button;
using ContextMenu = System.Windows.Controls.ContextMenu;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MenuItem = System.Windows.Controls.MenuItem;

namespace MundoBrowser;

public partial class TopBarView
{
    private long _extensionsFolderClosedByButtonTick;
    private int _openFolderItemContextMenuCount;

    public static readonly DependencyProperty IsExtensionsFolderOpenProperty =
        DependencyProperty.Register(
            nameof(IsExtensionsFolderOpen),
            typeof(bool),
            typeof(TopBarView),
            new PropertyMetadata(false));

    public bool IsExtensionsFolderOpen
    {
        get => (bool)GetValue(IsExtensionsFolderOpenProperty);
        set => SetValue(IsExtensionsFolderOpenProperty, value);
    }

    public static readonly DependencyProperty IsManagingExtensionsFolderProperty =
        DependencyProperty.Register(
            nameof(IsManagingExtensionsFolder),
            typeof(bool),
            typeof(TopBarView),
            new PropertyMetadata(false));

    public bool IsManagingExtensionsFolder
    {
        get => (bool)GetValue(IsManagingExtensionsFolderProperty);
        set => SetValue(IsManagingExtensionsFolderProperty, value);
    }

    private void ExtensionsFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsExtensionsFolderOpen)
        {
            IsExtensionsFolderOpen = false;
            return;
        }

        // Prevent immediate reopen when the click on the toggle button itself just dismissed the StaysOpen=False popup.
        if (Environment.TickCount64 - _extensionsFolderClosedByButtonTick < 350)
            return;

        GetMainWindow()?.CloseExtensionPopup();

        if (DataContext is MainViewModel vm)
        {
            IsManagingExtensionsFolder = !vm.HasFolderExtensions;
        }

        if (ExtensionsFolderPopup != null)
        {
            ExtensionsFolderPopup.PlacementTarget = ExtensionsFolderButton;
        }

        IsExtensionsFolderOpen = true;
    }

    private void ExtensionsFolderPopup_Closed(object? sender, EventArgs e)
    {
        if (ExtensionsFolderButton != null && ExtensionsFolderButton.IsMouseOver)
        {
            _extensionsFolderClosedByButtonTick = Environment.TickCount64;
        }

        IsManagingExtensionsFolder = false;

        if (_openFolderItemContextMenuCount == 0 && ExtensionsFolderPopup != null)
        {
            ExtensionsFolderPopup.StaysOpen = false;
        }
    }

    private void ExtensionsFolderPopupBorder_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && IsExtensionsFolderOpen)
        {
            IsExtensionsFolderOpen = false;
            e.Handled = true;
        }
    }

    private void ExtensionsFolderButton_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (ExtensionsFolderContextMenu == null)
            return;

        e.Handled = true;
        IsExtensionsFolderOpen = false;
        ExtensionsFolderContextMenu.DataContext = DataContext;
        ExtensionsFolderContextMenu.PlacementTarget = ExtensionsFolderButton;
        ExtensionsFolderContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        ExtensionsFolderContextMenu.IsOpen = true;
    }

    private void ToggleManageExtensionsFolder_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm && !vm.HasFolderExtensions)
        {
            IsManagingExtensionsFolder = true;
            return;
        }

        IsManagingExtensionsFolder = !IsManagingExtensionsFolder;
    }

    private void FolderExtensionItem_Click(object sender, RoutedEventArgs e)
    {
        string? id = ResolveExtensionIdFromSender(sender);
        if (string.IsNullOrEmpty(id))
            return;

        IsExtensionsFolderOpen = false;

        if (GetMainWindow() is MainWindow mw)
        {
            mw.ShowExtensionPopup(id, ExtensionsFolderButton);
        }
    }

    private void ManageExtensionToggle_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm)
            return;

        string? id = ResolveExtensionIdFromSender(sender);
        if (string.IsNullOrEmpty(id))
            return;

        var ext = vm.InstalledExtensions.FirstOrDefault(x => x.MatchesIdentifier(id));
        if (ext != null)
        {
            vm.SetExtensionInFolder(ext, !ext.IsInExtensionsFolder);
        }
    }

    private void MoveExtensionToFolder_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm)
            return;

        string? id = ResolveExtensionIdFromSender(sender);
        if (string.IsNullOrEmpty(id))
            return;

        vm.SetExtensionInFolder(id, inFolder: true);
    }

    private void PinExtensionToTopBar_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm)
            return;

        string? id = ResolveExtensionIdFromSender(sender);
        if (string.IsNullOrEmpty(id))
            return;

        vm.SetExtensionInFolder(id, inFolder: false);
        if (!vm.HasFolderExtensions && IsExtensionsFolderOpen)
        {
            IsManagingExtensionsFolder = true;
        }
    }

    private void FolderExtensionButton_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is Button btn && btn.ContextMenu != null)
        {
            e.Handled = true;
            if (ExtensionsFolderPopup != null)
            {
                ExtensionsFolderPopup.StaysOpen = true;
            }
            btn.ContextMenu.PlacementTarget = btn;
            btn.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            btn.ContextMenu.IsOpen = true;
        }
    }

    private void FolderItemContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        _openExtensionContextMenuCount++;
        _openFolderItemContextMenuCount++;
        if (ExtensionsFolderPopup != null)
        {
            ExtensionsFolderPopup.StaysOpen = true;
        }
    }

    private void FolderItemContextMenu_Closed(object sender, RoutedEventArgs e)
    {
        _openExtensionContextMenuCount = Math.Max(0, _openExtensionContextMenuCount - 1);
        _openFolderItemContextMenuCount = Math.Max(0, _openFolderItemContextMenuCount - 1);
        if (_openFolderItemContextMenuCount == 0 && ExtensionsFolderPopup != null)
        {
            ExtensionsFolderPopup.StaysOpen = false;
        }
    }

    private static string? ResolveExtensionIdFromSender(object sender)
    {
        if (sender is Button btn)
        {
            if (btn.Tag is string btnTag && !string.IsNullOrEmpty(btnTag))
                return btnTag;
            if (btn.DataContext is ExtensionInfo btnExtInfo)
                return btnExtInfo.Id;
        }

        if (sender is MenuItem mi)
        {
            if (mi.Tag is string tagId && !string.IsNullOrEmpty(tagId))
                return tagId;
            if (mi.DataContext is ExtensionInfo extInfo)
                return extInfo.Id;
            if (mi.Parent is ContextMenu cm && cm.PlacementTarget is Button targetBtn)
            {
                if (targetBtn.Tag is string targetTag && !string.IsNullOrEmpty(targetTag))
                    return targetTag;
                if (targetBtn.DataContext is ExtensionInfo targetExtInfo)
                    return targetExtInfo.Id;
            }
        }

        return null;
    }
}
