using System.Net;
using System.Net.NetworkInformation;
using Avalonia.Controls;
using MacExplorer.Controls;
using MacExplorer.Services;
using MacExplorer.Services.Impl;

namespace MacExplorer.Views.Dialogs;

public partial class LocalSendListeningDialog : DialogWindow
{
    private readonly ILocalSendService _service;
    internal static LocalSendListeningDialog? Active { get; private set; }

    public LocalSendListeningDialog(ILocalSendService service)
    {
        _service = service;
        InitializeComponent();
    }

    internal async Task ShowListeningAsync(Window owner)
    {
        if (Active != null)
        {
            if (Active.IsVisible) Active.Activate();
            return;
        }

        Active = this;
        using var closed = new CancellationTokenSource();
        Closed += (_, _) => closed.Cancel();
        try
        {
            var dialog = ShowDialog(owner);
            var starting = StartListeningAsync(closed.Token);
            await dialog;
            await starting;
        }
        finally
        {
            try { await _service.StopReceivingAsync(); }
            finally { Active = null; }
        }
    }

    private async Task StartListeningAsync(CancellationToken cancellationToken)
    {
        try
        {
            var addresses = await Task.Run(GetLocalAddresses, cancellationToken);
            if (addresses.Length == 0)
            {
                ReceiveStatus.Text = LocalizationText.Get("localsend.no_addresses");
                return;
            }

            await Task.Run(() => _service.StartReceivingAsync(cancellationToken), cancellationToken);
            if (cancellationToken.IsCancellationRequested) return;
            ReceiveAddresses.Text = string.Join(Environment.NewLine, addresses);
            ReceivePort.Text = _service.ListeningPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
            ReceiveStatus.Text = LocalizationText.Get("localsend.receive_instruction");
            ReceiveAddressGroup.IsVisible = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!cancellationToken.IsCancellationRequested) ReceiveStatus.Text = _service.LastError ?? ex.Message;
        }
    }

    private static string[] GetLocalAddresses()
        => NetworkInterface.GetAllNetworkInterfaces()
            .Where(network => network.OperationalStatus == OperationalStatus.Up)
            .SelectMany(network => network.GetIPProperties().UnicastAddresses)
            .Select(entry => entry.Address)
            .Where(address => !IPAddress.IsLoopback(address) && !address.IsIPv6LinkLocal)
            .Distinct()
            .OrderBy(address => address.AddressFamily)
            .Select(address => address.ToString())
            .ToArray();
}
