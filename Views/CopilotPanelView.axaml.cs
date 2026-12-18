using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using MacExplorer.Controls;

namespace MacExplorer.Views;

public partial class CopilotPanelView : UserControl
{
    internal event EventHandler<RoutedEventArgs>? ToggleHistoryRequested;
    internal event EventHandler<RoutedEventArgs>? NewSessionRequested;
    internal event EventHandler<RoutedEventArgs>? CloseRequested;
    internal event EventHandler<RoutedEventArgs>? RejectPlanRequested;
    internal event EventHandler<RoutedEventArgs>? ApprovePlanRequested;
    internal event EventHandler<DragEventArgs>? AttachmentDragOver;
    internal event EventHandler<DragEventArgs>? AttachmentDragLeave;
    internal event EventHandler<DragEventArgs>? AttachmentDrop;
    internal event EventHandler<RoutedEventArgs>? SendRequested;
    internal event EventHandler<RoutedEventArgs>? StopRequested;

    public CopilotPanelView()
    {
        Styles.Add(new Assets.CopilotButtonStyles());
        InitializeComponent();
    }

    internal Border Panel => CopilotPanel;
    internal Border HistoryPane => CopilotHistoryPane;
    internal StackPanel HistoryList => CopilotHistoryList;
    internal AppButton HistoryToggle => CopilotHistoryToggle;
    internal ScrollViewer TranscriptScroll => CopilotTranscriptScroll;
    internal StackPanel Transcript => CopilotTranscript;
    internal Border ApprovalCard => CopilotApprovalCard;
    internal TextBlock ApprovalText => CopilotApprovalText;
    internal AppButton ApproveButton => CopilotApproveButton;
    internal Border AttachmentDropZone => CopilotAttachmentDropZone;
    internal StackPanel AttachmentEmptyHint => CopilotAttachmentEmptyHint;
    internal ScrollViewer AttachmentScroll => CopilotAttachmentScroll;
    internal WrapPanel AttachmentList => CopilotAttachmentList;
    internal TextBox Input => CopilotInput;
    internal AppButton SendButton => CopilotSendButton;
    internal AppButton StopButton => CopilotStopButton;

    private void OnToggleHistoryClick(object? sender, RoutedEventArgs e) => ToggleHistoryRequested?.Invoke(sender, e);
    private void OnNewSessionClick(object? sender, RoutedEventArgs e) => NewSessionRequested?.Invoke(sender, e);
    private void OnCloseClick(object? sender, RoutedEventArgs e) => CloseRequested?.Invoke(sender, e);
    private void OnRejectPlanClick(object? sender, RoutedEventArgs e) => RejectPlanRequested?.Invoke(sender, e);
    private void OnApprovePlanClick(object? sender, RoutedEventArgs e) => ApprovePlanRequested?.Invoke(sender, e);
    private void OnAttachmentDragOver(object? sender, DragEventArgs e) => AttachmentDragOver?.Invoke(sender, e);
    private void OnAttachmentDragLeave(object? sender, DragEventArgs e) => AttachmentDragLeave?.Invoke(sender, e);
    private void OnAttachmentDrop(object? sender, DragEventArgs e) => AttachmentDrop?.Invoke(sender, e);
    private void OnSendClick(object? sender, RoutedEventArgs e) => SendRequested?.Invoke(sender, e);
    private void OnStopClick(object? sender, RoutedEventArgs e) => StopRequested?.Invoke(sender, e);
}
