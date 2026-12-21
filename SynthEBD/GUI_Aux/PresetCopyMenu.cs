using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SynthEBD;

/// <summary>Attached behavior that gives a preset list (ListBox, DataGrid, tile ScrollViewer) a
/// right-click menu with "Copy" (the preset name) and "Copy with weight" ("Name@Weight").
/// Enabled via <c>local:PresetCopyMenu.IsEnabled="True"</c> on the list. The row is found by
/// walking up from the clicked element to the first DataContext exposing a string
/// <c>PresetLabel</c> (or <c>Label</c>) property; its int <c>Weight</c>, when present, enables
/// the second item. Duck-typed so the many unrelated row VMs need no common interface. A row that
/// also exposes a <c>LiveSlot</c> (<see cref="LiveTileSlot"/>) gets a "Make Live Tile" / "Make Image"
/// item for the Body Type Profile image windows.</summary>
public static class PresetCopyMenu
{
    /// <summary>Attached <see cref="bool"/> property; setting it <c>true</c> installs the menu.</summary>
    public static readonly DependencyProperty IsEnabledProperty =
        DependencyProperty.RegisterAttached("IsEnabled", typeof(bool), typeof(PresetCopyMenu), new PropertyMetadata(false, IsEnabledChanged));

    /// <summary>Getter for the attached <see cref="IsEnabledProperty"/>.</summary>
    public static bool GetIsEnabled(DependencyObject obj) => (bool)obj.GetValue(IsEnabledProperty);

    /// <summary>Setter for the attached <see cref="IsEnabledProperty"/>.</summary>
    public static void SetIsEnabled(DependencyObject obj, bool value) => obj.SetValue(IsEnabledProperty, value);

    private static void IsEnabledChanged(DependencyObject obj, DependencyPropertyChangedEventArgs args)
    {
        if (obj is not FrameworkElement element) return;
        if ((bool)args.NewValue)
        {
            // WPF only raises ContextMenuOpening when an element on the route already has a
            // ContextMenu, so install an empty one and fill it per click.
            element.ContextMenu = new ContextMenu();
            element.ContextMenuOpening += OnContextMenuOpening;
        }
        else
        {
            element.ContextMenuOpening -= OnContextMenuOpening;
            element.ContextMenu = null;
        }
    }

    private static void OnContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var host = (FrameworkElement)sender;
        if (!TryFindPreset(e.OriginalSource as DependencyObject, host, out var label, out var weight))
        {
            e.Handled = true; // right-click on empty space / headers: no menu
            return;
        }

        var menu = host.ContextMenu;
        menu.Items.Clear();
        menu.Items.Add(MakeItem("Copy", label));
        if (weight.HasValue)
        {
            menu.Items.Add(MakeItem("Copy with weight", label + "@" + weight.Value));
        }

        // Image-window cells with Live Tile support also get their 3D toggle here: a cell-level
        // ContextMenu would replace this whole menu, since WPF opens only the nearest one.
        if (TryFindLiveSlot(e.OriginalSource as DependencyObject, host, out var slot))
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem { Header = slot.ToggleHeader, Command = slot.ToggleCommand });
        }
    }

    /// <summary>Walks from the clicked element up to <paramref name="host"/>, returning the first
    /// DataContext's <c>LiveSlot</c> (<see cref="LiveTileSlot"/>), if any.</summary>
    private static bool TryFindLiveSlot(DependencyObject? start, FrameworkElement host, out LiveTileSlot slot)
    {
        slot = null!;
        for (var current = start; current != null; current = GetParent(current))
        {
            if (current is FrameworkElement fe && fe.DataContext is { } dc && !ReferenceEquals(dc, host.DataContext)
                && dc.GetType().GetProperty("LiveSlot")?.GetValue(dc) is LiveTileSlot found)
            {
                slot = found;
                return true;
            }
            if (ReferenceEquals(current, host)) break;
        }
        return false;
    }

    private static MenuItem MakeItem(string header, string text)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) =>
        {
            try { Clipboard.SetText(text); }
            catch { } // clipboard briefly locked by another process; nothing useful to report
        };
        return item;
    }

    /// <summary>Walks from the clicked element up to <paramref name="host"/>, returning the first
    /// DataContext with a non-empty preset label.</summary>
    private static bool TryFindPreset(DependencyObject? start, FrameworkElement host, out string label, out int? weight)
    {
        label = "";
        weight = null;
        for (var current = start; current != null; current = GetParent(current))
        {
            if (current is FrameworkElement fe && fe.DataContext is { } dc && !ReferenceEquals(dc, host.DataContext))
            {
                var type = dc.GetType();
                var labelProp = type.GetProperty("PresetLabel") ?? type.GetProperty("Label");
                if (labelProp?.PropertyType == typeof(string) && labelProp.GetValue(dc) is string s && s.Length > 0)
                {
                    label = s;
                    if (type.GetProperty("Weight") is { } weightProp && weightProp.GetValue(dc) is int w)
                    {
                        weight = w;
                    }
                    return true;
                }
            }
            if (ReferenceEquals(current, host)) break;
        }
        return false;
    }

    // Run/Hyperlink inside a TextBlock are not Visuals, so fall back to the logical tree for them.
    private static DependencyObject? GetParent(DependencyObject current) =>
        current is Visual ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current);
}
