using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MeowQuery.Integration.Tests;

/// <summary>Speaks just enough TDS to let SqlClient log in with NTLM. It checks no password: it notes the DOMAIN\user that the
/// client's last NTLM message names, and lets it in or not. Any SQL gets one row with the number 3, which is also an
/// EngineEdition. Spike S5 uses it too.</summary>
internal sealed class FakeNtlmServer : IDisposable
{
    private static readonly byte[] Signature = "NTLMSSP\0"u8.ToArray();
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

    public FakeNtlmServer()
    {
        _listener.Start();
        _ = AcceptAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>One for each login: the application name, the account, and how the token was wrapped.</summary>
    public ConcurrentQueue<(string App, string Account, string Wrapping)> Logins { get; } = [];

    /// <summary>Refuse logins as SQL Server does when the domain doesn't know the account or the password.</summary>
    public bool Refuse { get; set; }

    public ConcurrentQueue<string> Errors { get; } = [];

    public void Dispose() => _listener.Stop();

    private async Task AcceptAsync()
    {
        try
        {
            while (true) _ = ServeAsync(await _listener.AcceptTcpClientAsync());
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        try
        {
            using var _ = client;
            var stream = client.GetStream();
            await ReadAsync(stream); // PRELOGIN
            // VERSION 16.0, ENCRYPTION not supported, INSTOPT, THREADID, MARS off.
            await WriteAsync(stream, [0, 0, 26, 0, 6, 1, 0, 32, 0, 1, 2, 0, 33, 0, 1, 3, 0, 34, 0, 0, 4, 0, 34, 0, 1, 0xFF, 16, 0, 0x10, 0, 0, 0, 2, 0, 0]);
            var login = await ReadAsync(stream);
            var app = Encoding.Unicode.GetString(login, Short(login, 48), Short(login, 50) * 2);
            var first = login.AsSpan(Short(login, 78), Short(login, 80)).ToArray();
            var spnego = first.Length > 0 && first[0] == 0x60;
            if (first.AsSpan().IndexOf(Signature) < 0) throw new InvalidOperationException("no NTLM in the first token: " + Convert.ToHexString(first));
            var challenge = Challenge();
            if (spnego) challenge = Wrap(challenge);
            await WriteAsync(stream, [0xED, (byte)challenge.Length, (byte)(challenge.Length >> 8), .. challenge]);
            var last = await ReadAsync(stream);
            var ntlm = last[last.AsSpan().IndexOf(Signature)..];
            Logins.Enqueue((app, $@"{Text(ntlm, 28)}\{Text(ntlm, 36)}", spnego ? "SPNEGO" : "raw NTLM"));
            if (Refuse)
            {
                var text = "Login failed. The login is from an untrusted domain and cannot be used with Integrated authentication.";
                byte[] error = [.. BitConverter.GetBytes(18452), 1, 14, (byte)text.Length, 0, .. Encoding.Unicode.GetBytes(text), 0, 0, 1, 0, 0, 0];
                await WriteAsync(stream, [0xAA, (byte)error.Length, (byte)(error.Length >> 8), .. error, 0xFD, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
                return;
            }
            var name = Encoding.Unicode.GetBytes("Fake");
            byte[] ack = [1, 0x74, 0, 0, 4, 4, .. name, 16, 0, 0x10, 0];
            await WriteAsync(stream, [0xAD, (byte)ack.Length, 0, .. ack, 0xFD, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
            while (true)
            {
                await ReadAsync(stream);
                // COLMETADATA with one int column, ROW, DONE.
                await WriteAsync(stream, [0x81, 1, 0, 0, 0, 0, 0, 1, 0, 0x26, 4, 0, 0xD1, 4, 3, 0, 0, 0, 0xFD, 0x10, 0, 0xC1, 0, 1, 0, 0, 0, 0, 0, 0, 0]);
            }
        }
        catch (EndOfStreamException) { }
        catch (IOException) { }
        catch (Exception e) { Errors.Enqueue(e.ToString()); }
    }

    private static int Short(byte[] data, int at) => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(at));

    private static string Text(byte[] ntlm, int at) => Encoding.Unicode.GetString(ntlm, BinaryPrimitives.ReadInt32LittleEndian(ntlm.AsSpan(at + 4)), Short(ntlm, at));

    private static byte[] Challenge()
    {
        var target = Encoding.Unicode.GetBytes("FAKE");
        List<byte> info = [];
        foreach (var (id, value) in new[] { (2, "FAKE"), (1, "FAKESQL"), (4, "fake.example"), (3, "fakesql.fake.example") })
        {
            var bytes = Encoding.Unicode.GetBytes(value);
            info.AddRange([(byte)id, 0, (byte)bytes.Length, 0, .. bytes]);
        }
        info.AddRange([7, 0, 8, 0, .. BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()), 0, 0, 0, 0]);
        var message = new byte[56 + target.Length + info.Count];
        Signature.CopyTo(message, 0);
        message[8] = 2;
        Field(12, target.Length, 56);
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(20), 0xE2898235);
        Random.Shared.NextBytes(message.AsSpan(24, 8));
        Field(40, info.Count, 56 + target.Length);
        message[48] = 10;
        message[55] = 15;
        target.CopyTo(message, 56);
        info.CopyTo(message, 56 + target.Length);
        return message;

        void Field(int at, int length, int offset)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(at), (ushort)length);
            BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(at + 2), (ushort)length);
            BinaryPrimitives.WriteInt32LittleEndian(message.AsSpan(at + 4), offset);
        }
    }

    /// <summary>A NegTokenResp: go on, with NTLM.</summary>
    private static byte[] Wrap(byte[] token) => Der(0xA1, Der(0x30, [0xA0, 3, 0x0A, 1, 1, 0xA1, 0x0C, 6, 0x0A, 0x2B, 6, 1, 4, 1, 0x82, 0x37, 2, 2, 0x0A, .. Der(0xA2, Der(4, token))]));

    private static byte[] Der(byte tag, byte[] body) => body.Length switch
    {
        < 128 => [tag, (byte)body.Length, .. body],
        < 256 => [tag, 0x81, (byte)body.Length, .. body],
        _ => [tag, 0x82, (byte)(body.Length >> 8), (byte)body.Length, .. body],
    };

    internal static async Task<byte[]> ReadAsync(NetworkStream stream)
    {
        using var message = new MemoryStream();
        var header = new byte[8];
        do
        {
            await stream.ReadExactlyAsync(header);
            var body = new byte[BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2)) - 8];
            await stream.ReadExactlyAsync(body);
            message.Write(body);
        }
        while ((header[1] & 1) == 0);
        return message.ToArray();
    }

    internal static async Task WriteAsync(NetworkStream stream, byte[] body)
    {
        var length = body.Length + 8;
        await stream.WriteAsync(new byte[] { 4, 1, (byte)(length >> 8), (byte)length, 0, 0, 1, 0 }.Concat(body).ToArray());
    }
}
