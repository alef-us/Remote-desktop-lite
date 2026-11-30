using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using RemoteDesktop.Protocol;

namespace RemoteDesktop.Transport;

public sealed record AutomaticGrant(int Left, int Top, int Width, int Height, string MonitorDeviceName)
{
    public Rectangle Bounds => new(Left, Top, Width, Height);
    public static AutomaticGrant For(Rectangle bounds, string monitorDeviceName) =>
        new(bounds.Left, bounds.Top, bounds.Width, bounds.Height, monitorDeviceName);
}

public sealed record TrustedDevice(string PublicKey, string Name, AutomaticGrant? Automatic = null, bool Confirmed = true)
{
    public string Id => DeviceAuthentication.Fingerprint(PublicKey);
    public override string ToString() => Name + " [" + Id[..12] + "]" +
        (!Confirmed ? " - pairing incomplete" : Automatic is null ? "" : " - automatic");
}

public sealed class DeviceIdentity : IDeviceSigner, IDisposable
{
    private sealed record State(int Version, string PublicKey, List<TrustedDevice> Peers);
    private readonly string _file;
    private readonly CngKey _key;
    private readonly ECDsaCng _signer;
    private State _state;
    private byte[]? _snapshot;
    public string PublicKey => _state.PublicKey;
    public string Id => DeviceAuthentication.Fingerprint(PublicKey);
    public IReadOnlyList<TrustedDevice> Peers => _state.Peers.AsReadOnly();
    public static string DefaultDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "RemoteDesktopLite", "Identity");

    public DeviceIdentity(string? directory = null)
    {
        directory = Path.GetFullPath(directory ?? DefaultDirectory);
        _file = Path.Combine(directory, "identity.json");
        string keyName = KeyName(directory);
        RestrictDirectory(directory);
        bool exists = File.Exists(_file), keyExists = CngKey.Exists(keyName, CngProvider.MicrosoftSoftwareKeyStorageProvider);
        if (exists != keyExists)
            throw new InvalidDataException("Identity key/store is missing. Reset identity explicitly and pair again.");
        CngKey? key = null;
        ECDsaCng? signer = null;
        try
        {
            key = keyExists ? CngKey.Open(keyName, CngProvider.MicrosoftSoftwareKeyStorageProvider) :
                CngKey.Create(CngAlgorithm.ECDsaP256, keyName, new CngKeyCreationParameters
                {
                    Provider = CngProvider.MicrosoftSoftwareKeyStorageProvider,
                    ExportPolicy = CngExportPolicies.None,
                    KeyUsage = CngKeyUsages.Signing
                });
            signer = new ECDsaCng(key);
            string publicKey = Convert.ToBase64String(signer.ExportSubjectPublicKeyInfo());
            _snapshot = exists ? ReadBounded(_file) : null;
            _state = exists ? JsonSerializer.Deserialize<State>(_snapshot!)
                ?? throw new InvalidDataException("Identity store is empty.") : new State(1, publicKey, []);
            if (_state.Version != 1 || _state.PublicKey != publicKey || _state.Peers is null || _state.Peers.Count > 100 ||
                key.ExportPolicy != CngExportPolicies.None)
                throw new InvalidDataException("Identity key/store is invalid or mismatched.");
            foreach (var peer in _state.Peers)
                if (peer is null || !DeviceAuthentication.ValidName(peer.Name) ||
                    peer.Id == Id || (peer.Automatic is { } grant && (!peer.Confirmed || grant.Width <= 0 ||
                        grant.Height <= 0 || string.IsNullOrWhiteSpace(grant.MonitorDeviceName))))
                    throw new InvalidDataException("Invalid trusted-device policy.");
            if (_state.Peers.Select(peer => peer.Id).Distinct().Count() != _state.Peers.Count)
                throw new InvalidDataException("Duplicate trusted-device identity.");
            _key = key; _signer = signer;
            if (!exists) Save(_state);
        }
        catch
        {
            signer?.Dispose();
            if (!keyExists && key != null) key.Delete();
            key?.Dispose();
            throw;
        }
    }

    private static byte[] ReadBounded(string file)
    {
        using var stream = File.OpenRead(file);
        if (stream.Length > 65536) throw new InvalidDataException("Identity store is too large.");
        byte[] data = new byte[checked((int)stream.Length)];
        stream.ReadExactly(data);
        return data;
    }

    private static string KeyName(string directory) =>
        "RemoteDesktopLite.v1." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(directory.ToUpperInvariant())));

    private static void RestrictDirectory(string directory)
    {
        var sid = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("Windows profile identity unavailable.");
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        security.SetOwner(sid);
        security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        var info = new DirectoryInfo(directory);
        if (!info.Exists) info.Create(security); else info.SetAccessControl(security);
    }

    private void Save(State state)
    {
        using var mutex = new Mutex(false, @"Local\" + KeyName(Path.GetDirectoryName(_file)!));
        bool locked = false;
        try
        {
            try { locked = mutex.WaitOne(TimeSpan.FromSeconds(3)); }
            catch (AbandonedMutexException) { locked = true; }
            if (!locked) throw new IOException("Identity store is busy.");
            EnsureCurrent();
            Write(state);
        }
        finally { if (locked) mutex.ReleaseMutex(); }
    }

    public void EnsureCurrent()
    {
        if (_snapshot == null)
        {
            if (File.Exists(_file)) throw new InvalidDataException("Identity store appeared concurrently. Reopen the application.");
        }
        else if (!File.Exists(_file) || !ReadBounded(_file).AsSpan().SequenceEqual(_snapshot))
            throw new InvalidDataException("Identity store changed or was lost. Stop and reopen the application; reset only if necessary.");
    }

    private void Write(State state)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(state);
        if (bytes.Length > 65536) throw new InvalidDataException("Identity policy is too large.");
        string temporary = _file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(true);
            }
            File.Move(temporary, _file, true);
            _state = state;
            _snapshot = bytes;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public TrustedDevice? Find(string publicKey) => _state.Peers.SingleOrDefault(peer => peer.PublicKey == publicKey);

    public void Pair(string publicKey, string name, bool confirmed = true)
    {
        string id = DeviceAuthentication.Fingerprint(publicKey);
        if (id == Id || !DeviceAuthentication.ValidName(name)) throw new InvalidDataException("Invalid pairing identity.");
        if (Find(publicKey) != null) return;
        if (_state.Peers.Count >= 100) throw new InvalidDataException("Trusted-device limit reached.");
        Save(_state with { Peers = [.. _state.Peers, new(publicKey, name, Confirmed: confirmed)] });
    }

    public void ConfirmPair(string publicKey)
    {
        if (Find(publicKey) is null) throw new InvalidOperationException("Device is not paired.");
        Save(_state with { Peers = _state.Peers.Select(peer => peer.PublicKey == publicKey ?
            peer with { Confirmed = true } : peer).ToList() });
    }

    public void SetAutomatic(string publicKey, Rectangle? bounds, string? monitorDeviceName = null)
    {
        if (Find(publicKey)?.Confirmed != true) throw new InvalidOperationException("Device pairing is not complete.");
        if (bounds is { } rectangle && (rectangle.Width <= 0 || rectangle.Height <= 0 || string.IsNullOrWhiteSpace(monitorDeviceName)))
            throw new InvalidDataException("Invalid automatic-access monitor.");
        Save(_state with { Peers = _state.Peers.Select(peer => peer.PublicKey == publicKey ?
            peer with { Automatic = bounds is { } b ? AutomaticGrant.For(b, monitorDeviceName!) : null } : peer).ToList() });
    }

    public void Forget(string publicKey) =>
        Save(_state with { Peers = _state.Peers.Where(peer => peer.PublicKey != publicKey).ToList() });

    public string Sign(byte[] transcript) => Convert.ToBase64String(_signer.SignData(transcript, HashAlgorithmName.SHA256,
        DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

    public static void Reset(string? directory = null)
    {
        directory = Path.GetFullPath(directory ?? DefaultDirectory);
        string name = KeyName(directory);
        if (CngKey.Exists(name, CngProvider.MicrosoftSoftwareKeyStorageProvider))
        {
            using var key = CngKey.Open(name, CngProvider.MicrosoftSoftwareKeyStorageProvider);
            key.Delete();
        }
        string file = Path.Combine(directory, "identity.json");
        if (File.Exists(file)) File.Delete(file);
    }

    public void Dispose() { _signer.Dispose(); _key.Dispose(); }
}
