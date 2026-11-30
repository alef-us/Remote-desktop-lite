using RemoteDesktop.Protocol;
using RemoteDesktop.Spike.UI;

namespace RemoteDesktop.Transport;

internal static class TrustDialogs
{
    public static bool ConfirmPair(IWin32Window owner, DeviceIdentity identity, string peerKey, string name)
    {
        using var dialog = new Form { Text = "Verify device pairing", ClientSize = new Size(740, 280),
            StartPosition = FormStartPosition.CenterParent };
        var fingerprints = new TextBox { Multiline = true, ReadOnly = true, Left = 12, Top = 50, Width = 710, Height = 115,
            Text = $"This device:\r\n{identity.Id}\r\n\r\nPeer ({name}):\r\n{DeviceAuthentication.Fingerprint(peerKey)}" };
        var verified = new CheckBox { Text = "I independently compared BOTH full fingerprints on the other device.", Left = 12, Top = 180, Width = 710 };
        var ok = new Button { Text = "Pair device", Left = 12, Top = 220, Width = 130, Enabled = false, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "Cancel", Left = 155, Top = 220, DialogResult = DialogResult.Cancel };
        dialog.Controls.Add(new Label { Left = 12, Top = 12, AutoSize = true,
            Text = "Compare through a trusted independent channel, not through the signaling server." });
        dialog.Controls.Add(fingerprints); dialog.Controls.Add(verified); dialog.Controls.Add(ok); dialog.Controls.Add(cancel);
        verified.CheckedChanged += (_, _) => ok.Enabled = verified.Checked;
        dialog.CancelButton = cancel;
        dialog.ActiveControl = cancel;
        return dialog.ShowDialog(owner) == DialogResult.OK && verified.Checked;
    }

    public static void Manage(IWin32Window owner, DeviceIdentity identity, MonitorInfo? monitor,
        Action<string> terminate, Action<string> failClosed)
    {
        using var dialog = new Form { Text = "Trusted devices", ClientSize = new Size(760, 300),
            StartPosition = FormStartPosition.CenterParent };
        var list = new ListBox { Left = 12, Top = 40, Width = 730, Height = 170 };
        var automatic = new Button { Text = "Enable automatic", Left = 12, Top = 230, Width = 160, Enabled = monitor != null };
        var disable = new Button { Text = "Disable automatic", Left = 182, Top = 230, Width = 160, Enabled = monitor != null };
        var forget = new Button { Text = "Forget device", Left = 352, Top = 230, Width = 150 };
        list.SelectedIndexChanged += (_, _) =>
        {
            automatic.Enabled = monitor != null && list.SelectedItem is TrustedDevice { Confirmed: true };
            disable.Enabled = automatic.Enabled;
        };
        void Refresh()
        {
            list.Items.Clear();
            foreach (var peer in identity.Peers) list.Items.Add(peer);
        }
        void Change(Action<TrustedDevice> action)
        {
            if (list.SelectedItem is not TrustedDevice peer) return;
            try { action(peer); Refresh(); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
            {
                failClosed(ex.Message);
                MessageBox.Show(dialog, ex.Message, "Trust policy error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                dialog.Close();
            }
        }
        automatic.Click += (_, _) => Change(peer =>
        {
            if (MessageBox.Show(dialog, $"Allow {peer} to VIEW and CONTROL this selected monitor without session confirmation?\n\nThe host must be running in an unlocked Windows session.",
                "Enable automatic access", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                identity.SetAutomatic(peer.PublicKey, monitor?.CurrentBounds ?? throw new InvalidOperationException("Selected monitor is unavailable."),
                    monitor.DeviceName);
        });
        disable.Click += (_, _) => Change(peer => { terminate(peer.PublicKey); identity.SetAutomatic(peer.PublicKey, null); });
        forget.Click += (_, _) => Change(peer =>
        {
            if (MessageBox.Show(dialog, "Remove trust and require new pairing?", "Forget device",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            terminate(peer.PublicKey);
            identity.Forget(peer.PublicKey);
        });
        dialog.Controls.Add(new Label { Left = 12, Top = 12, AutoSize = true, Text = "Pairing alone does not enable automatic access." });
        dialog.Controls.Add(list); dialog.Controls.Add(automatic); dialog.Controls.Add(disable); dialog.Controls.Add(forget);
        Refresh();
        dialog.ShowDialog(owner);
    }

    public static DeviceIdentity Open(IWin32Window owner, string? directory = null)
    {
        try { return new DeviceIdentity(directory); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or
            System.Security.Cryptography.CryptographicException or UnauthorizedAccessException)
        {
            if (MessageBox.Show(owner, ex.Message + "\n\nReset identity and ALL local trust? Other devices must forget the old key and pair again.",
                "Identity unavailable", MessageBoxButtons.YesNo, MessageBoxIcon.Error, MessageBoxDefaultButton.Button2) != DialogResult.Yes) throw;
            DeviceIdentity.Reset(directory);
            return new DeviceIdentity(directory);
        }
    }
}
