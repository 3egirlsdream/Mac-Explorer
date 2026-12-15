using Avalonia.Controls;
using Avalonia.Interactivity;
using MacExplorer.Controls;

namespace MacExplorer.Views;

public partial class TaskOverlayPanelView : UserControl
{
    internal event EventHandler<RoutedEventArgs>? ClearAllRequested;
    internal event EventHandler<RoutedEventArgs>? ClearCompletedRequested;
    internal event EventHandler<RoutedEventArgs>? CloseRequested;

    public TaskOverlayPanelView()
    {
        InitializeComponent();
    }

    internal Border OverlayPanel => TaskOverlayPanel;
    internal Border MotionHost => TaskPanelMotionHost;
    internal TextBlock TitleBlock => TaskPanelTitle;
    internal TextBlock RunningCountBlock => TaskRunningCountText;
    internal MenuItem CancelAllMenuItem => CancelAllTasksMenuItem;
    internal MenuItem ClearFinishedMenuItem => ClearFinishedTasksMenuItem;
    internal AppButton ClearCompletedBtn => ClearCompletedButton;
    internal AppButton CloseBtn => ClosePanelButton;
    internal ScrollViewer ListScrollViewer => TaskListScrollViewer;
    internal StackPanel ItemsStack => TaskItemsPanel;

    private void OnClearAllTasksClick(object? sender, RoutedEventArgs e)
        => ClearAllRequested?.Invoke(sender, e);

    private void OnClearCompletedClick(object? sender, RoutedEventArgs e)
        => ClearCompletedRequested?.Invoke(sender, e);

    private void OnClosePanelClick(object? sender, RoutedEventArgs e)
        => CloseRequested?.Invoke(sender, e);
}
