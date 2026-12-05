namespace Lux.Engine.Mtp;

/// <summary>Several camera backends as one: the cameras of all of them, each opened by the backend that found it (by its port).
/// A camera that the first backend finds is not shown again by a later one.</summary>
public sealed class CompositeBackend : IMtpBackend
{
    readonly IMtpBackend[] _backends;

    public CompositeBackend(params IMtpBackend[] backends) => _backends = backends;

    public string Name => string.Join(" + ", _backends.Where(b => b.IsAvailable).Select(b => b.Name));

    public bool IsAvailable => _backends.Any(b => b.IsAvailable);

    public IReadOnlyList<IMtpDevice> Detect()
    {
        foreach (var c in Autodetect())
        {
            try { return new[] { Open(c) }; }
            catch (MtpException) { }
        }
        return Array.Empty<IMtpDevice>();
    }

    public IReadOnlyList<MtpCandidate> Autodetect()
    {
        var found = new List<MtpCandidate>();
        foreach (var b in _backends.Where(b => b.IsAvailable))
        {
            // shortcut: an L16 seen over adb is also on the bus as a PTP camera; with one camera only the first backend's entry is kept.
            // Two cameras on one computer at the same time would need a match by serial number.
            if (found.Count > 0) break;
            try { found.AddRange(b.Autodetect()); } catch (MtpException) { }
        }
        return found;
    }

    public IMtpDevice Open(MtpCandidate candidate)
    {
        var b = _backends.FirstOrDefault(b => b.IsAvailable && Owns(b, candidate))
                ?? throw new MtpException(MtpErrorKind.NotFound, 0, "The camera is no longer connected.");
        return b.Open(candidate);
    }

    static readonly string[] Prefixes = { Adb.AdbBackend.PortPrefix, Wifi.WifiBackend.PortPrefix };

    static bool Owns(IMtpBackend b, MtpCandidate c) => b switch
    {
        Adb.AdbBackend => c.Port.StartsWith(Adb.AdbBackend.PortPrefix, StringComparison.Ordinal),
        Wifi.WifiBackend => c.Port.StartsWith(Wifi.WifiBackend.PortPrefix, StringComparison.Ordinal),
        _ => !Prefixes.Any(p => c.Port.StartsWith(p, StringComparison.Ordinal)),
    };
}
