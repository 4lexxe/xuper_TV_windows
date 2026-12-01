using System.Windows;

namespace XuperApp;

public partial class WatchRoomWindow : Window
{
    private readonly MainWindow _main;

    internal WatchRoomWindow(MainWindow main)
    {
        _main = main;
        InitializeComponent();
        HostAddress.Text = _suggestedLocal = MainWindow.SuggestRoomAddress();
        Refresh();
    }

    internal void Refresh()
    {
        ConnectionOptions.Visibility = _main.HasWatchRoom ? Visibility.Collapsed : Visibility.Visible;
        InvitePanel.Visibility = _main.HostsWatchRoom ? Visibility.Visible : Visibility.Collapsed;
        LeaveButton.Visibility = _main.HasWatchRoom ? Visibility.Visible : Visibility.Collapsed;
        LeaveButton.Content = _main.HostsWatchRoom ? "Cerrar la sala" : "Salir de la sala";
        StatusText.Text = _main.WatchRoomStatus;
        UpdateInvite();
    }

    private void Host_Click(object sender, RoutedEventArgs e) => _main.HostWatchRoom();
    private void Join_Click(object sender, RoutedEventArgs e) => _main.JoinWatchRoom(JoinCode.Text);
    private void Leave_Click(object sender, RoutedEventArgs e) => _main.LeaveWatchRoom();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private void Address_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e) => UpdateInvite();

    /// <summary>El UPnP resolvió la IP pública — la usa si el campo sigue con la sugerida local.</summary>
    internal void UsePublicAddress(string publicIp)
    {
        if (HostAddress.Text == _suggestedLocal)
            HostAddress.Text = publicIp;
    }

    private string _suggestedLocal = "";

    private void UpdateInvite()
    {
        if (InviteCode == null) return;
        var invite = _main.BuildWatchRoomInvite(HostAddress.Text);
        if (InviteCode.Text != invite) InviteCode.Text = invite;
        CopyButton.IsEnabled = invite.Length != 0;
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(InviteCode.Text);
            StatusText.Text = "Invitación copiada.";
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            InviteCode.Focus();
            InviteCode.SelectAll();
        }
    }
}
