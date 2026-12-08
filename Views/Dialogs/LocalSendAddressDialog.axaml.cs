using Avalonia.Interactivity;
using MacExplorer.Controls;
using MacExplorer.Services;
using MacExplorer.Services.Impl;

namespace MacExplorer.Views.Dialogs;

public partial class LocalSendAddressDialog : DialogWindow
{
    private readonly ILocalSendService _service;
    private readonly CancellationTokenSource _closed = new();
    private bool _connecting;

    public LocalSendAddressDialog(ILocalSendService service)
    {
        _service = service;
        InitializeComponent();
        Opened += (_, _) => AddressBox.Focus();
        Closed += (_, _) =>
        {
            _closed.Cancel();
            if (!_connecting) _closed.Dispose();
        };
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close();

    private async void OnConnect(object? sender, RoutedEventArgs e)
    {
        if (_connecting) return;
        if (!int.TryParse(PortBox.Text, out var port) || port is < 1 or > 65535)
        {
            StatusText.Text = LocalizationText.Get("端口须为 1–65535。");
            return;
        }
        _connecting = true;
        ConnectButton.IsEnabled = false;
        AddressBox.IsEnabled = false;
        PortBox.IsEnabled = false;
        StatusText.Text = LocalizationText.Get("正在连接…");
        try
        {
            var peer = await _service.ConnectByAddressAsync(AddressBox.Text?.Trim() ?? "", port, _closed.Token);
            if (_closed.IsCancellationRequested) return;
            Close(peer);
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested) { return; }
        catch (OperationCanceledException)
        {
            StatusText.Text = _service.Enabled ? LocalizationText.Get("连接超时。") : LocalizationText.Get("LocalSend 已关闭。");
        }
        catch (Exception ex) { StatusText.Text = LocalizationText.Get("连接失败：") + ex.Message; }
        finally
        {
            _connecting = false;
            if (_closed.IsCancellationRequested) _closed.Dispose();
            else
            {
                ConnectButton.IsEnabled = true;
                AddressBox.IsEnabled = true;
                PortBox.IsEnabled = true;
            }
        }
    }
}
