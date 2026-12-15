using MacExplorer.ViewModels;

namespace MacExplorer.Views;

/// <summary>Notifies lazy sub-pages hosted inside a reused workspace slot when the bound tab changes.</summary>
internal interface IWorkspaceTabChangeAware
{
    void OnTabChanging(ExplorerTabViewModel? oldTab, ExplorerTabViewModel? newTab);
}
