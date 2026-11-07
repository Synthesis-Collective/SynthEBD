using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace SynthEBD;

/// <summary>
/// Interaction logic for Window_AnnotationPanel.xaml — the annotation queue's Panel, opened from the
/// queue's Open Panel button. Code-behind disposes the view model on close (cancelling any renders
/// still queued for it and unhooking it from the queue and editor), routes Ctrl + wheel to the
/// cell zoom, and scrolls the Find box's hit into view.
/// </summary>
public partial class Window_AnnotationPanel : Window
{
    public Window_AnnotationPanel()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is VM_AnnotationPanel oldVm) oldVm.ScrollToCellRequested -= ScrollToCell;
            if (e.NewValue is VM_AnnotationPanel newVm) newVm.ScrollToCellRequested += ScrollToCell;
        };
        Closed += (_, _) =>
        {
            if (DataContext is VM_AnnotationPanel vm)
            {
                vm.ScrollToCellRequested -= ScrollToCell;
                vm.Dispose();
            }
        };
    }

    /// <summary>Ctrl + wheel zooms the cells instead of scrolling; a plain wheel scrolls as usual.</summary>
    private void OnCellsPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0 || DataContext is not VM_AnnotationPanel vm) return;
        vm.ZoomCells(e.Delta);
        e.Handled = true;
    }

    /// <summary>Brings a Find hit into view. Deferred to Loaded priority: a find that changed page has
    /// just rebuilt the cells, and their containers are not laid out until then.</summary>
    private void ScrollToCell(VM_AnnotationPanelCell cell)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (CellsList.ItemContainerGenerator.ContainerFromItem(cell) is FrameworkElement container)
            {
                container.BringIntoView();
            }
        });
    }
}
