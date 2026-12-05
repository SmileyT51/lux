using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Lux.Engine.Mtp.Wifi;

/// <summary>A minimal mDNS (DNS-SD) browser: one PTR question for a service type, answered by the devices that offer it. It reads the
/// SRV (port) and A (IPv4 address) records that the answers carry and returns "address:port" for each. Enough for Android's NSD, which
/// sends all three in one reply.</summary>
internal static class Mdns
{
    static readonly IPEndPoint Group = new(IPAddress.Parse("224.0.0.251"), 5353);

    public static IReadOnlyList<string> Find(string service, TimeSpan wait)
    {
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));   // a one-shot query from a random port: answers come back by unicast
        var q = Query(service);
        udp.Send(q, q.Length, Group);
        var found = new List<string>();
        var end = DateTime.UtcNow + wait;
        while (DateTime.UtcNow < end)
        {
            udp.Client.ReceiveTimeout = Math.Max(1, (int)(end - DateTime.UtcNow).TotalMilliseconds);
            IPEndPoint? from = null;
            byte[] data;
            try { data = udp.Receive(ref from); }
            catch (SocketException) { break; }
            foreach (var e in Parse(data, service, from?.Address))
                if (!found.Contains(e)) found.Add(e);
        }
        return found;
    }

    internal static byte[] Query(string name)
    {
        var b = new List<byte> { 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0 };   // id 0, flags 0, one question
        foreach (var label in name.Trim('.').Split('.'))
        {
            var l = Encoding.UTF8.GetBytes(label);
            b.Add((byte)l.Length); b.AddRange(l);
        }
        b.AddRange(new byte[] { 0, 0, 12, 0x80, 1 });   // end of name, type PTR, class IN with the unicast-response bit
        return b.ToArray();
    }

    /// <summary>"address:port" for each SRV record of a reply that answers <paramref name="service"/>; the address from the reply's A
    /// record for the SRV target, else the sender's address.</summary>
    internal static IEnumerable<string> Parse(byte[] p, string service, IPAddress? sender)
    {
        if (p.Length < 12) return Array.Empty<string>();
        int qd = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(4)), rr = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(6))
               + BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(8)) + BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(10));
        int o = 12;
        try
        {
            for (int i = 0; i < qd; i++) { Name(p, ref o); o += 4; }
            var srv = new List<(string Target, int Port)>();
            var a = new Dictionary<string, IPAddress>(StringComparer.OrdinalIgnoreCase);
            bool answers = false;
            for (int i = 0; i < rr; i++)
            {
                string name = Name(p, ref o);
                int type = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(o));
                int len = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(o + 8));
                int d = o + 10;
                if (type == 12 && name.Equals(service.Trim('.'), StringComparison.OrdinalIgnoreCase)) answers = true;
                if (type == 33) { int dd = d + 6; srv.Add((Name(p, ref dd), BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(d + 4)))); }
                if (type == 1 && len == 4) a[name] = new IPAddress(p.AsSpan(d, 4));
                o = d + len;
            }
            if (!answers) return Array.Empty<string>();
            return srv.Select(s => (a.TryGetValue(s.Target, out var ip) ? ip : sender) is { } addr ? $"{addr}:{s.Port}" : null)
                      .OfType<string>().ToList();
        }
        catch (ArgumentOutOfRangeException) { return Array.Empty<string>(); }
        catch (IndexOutOfRangeException) { return Array.Empty<string>(); }
    }

    /// <summary>A DNS name at <paramref name="o"/>, with compression pointers; <paramref name="o"/> ends after the name.</summary>
    static string Name(byte[] p, ref int o)
    {
        var parts = new List<string>();
        int pos = o, jumps = 0;
        bool jumped = false;
        while (true)
        {
            int len = p[pos];
            if (len == 0) { pos++; break; }
            if ((len & 0xC0) == 0xC0)
            {
                if (++jumps > 16) throw new IndexOutOfRangeException();
                int target = ((len & 0x3F) << 8) | p[pos + 1];
                if (!jumped) { o = pos + 2; jumped = true; }
                pos = target;
                continue;
            }
            parts.Add(Encoding.UTF8.GetString(p, pos + 1, len));
            pos += len + 1;
        }
        if (!jumped) o = pos;
        return string.Join('.', parts);
    }
}
