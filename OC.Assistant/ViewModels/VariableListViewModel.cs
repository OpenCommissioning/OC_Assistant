using CommunityToolkit.Mvvm.ComponentModel;

namespace OC.Assistant.ViewModels;

/// <summary>
/// A filterable list of either the input or the output variables, used by the <see cref="VariablesViewerViewModel"/>.
/// </summary>
public partial class VariableListViewModel(string title) : ObservableObject
{
    private IReadOnlyList<VariableViewModel> _variables = [];

    public string Title { get; } = title;

    [ObservableProperty]
    public partial IReadOnlyList<VariableViewModel> Items { get; private set; } = [];

    [ObservableProperty]
    public partial string Filter { get; set; } = "";

    [ObservableProperty]
    public partial int Count { get; private set; }

    partial void OnFilterChanged(string value) => ApplyFilter();

    /// <summary>
    /// Replaces all variables of the list.
    /// </summary>
    public void SetVariables(IReadOnlyList<VariableViewModel> variables)
    {
        _variables = variables;
        Count = variables.Count;
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var filter = Filter.Trim();
        Items = filter.Length == 0
            ? _variables
            : _variables.Where(x => x.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();
    }
}
