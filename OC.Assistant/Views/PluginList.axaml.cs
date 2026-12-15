using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using OC.Assistant.ViewModels;

namespace OC.Assistant.Views;

public partial class PluginList : Border
{
    public PluginList()
    {
        InitializeComponent();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);

        // Clicking on an empty area of the container deselects the current plugin.
        if (e.Source is Visual source && source.FindAncestorOfType<ListBoxItem>(true) is not null) return;
        if (DataContext is PluginListViewModel viewModel) viewModel.SelectedPlugin = null;
    }
}
