using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MeowQuery.Integration.Tests;

/// <summary>Speaks just enough TDS to let SqlClient log in with an Entra token, and answers the managed identity requests that give out
/// that token. No Azure and no account is involved. Any SQL gets one row with the number 3, which is also an EngineEdition.</summary>
internal sealed class FakeEntraServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly HttpListener _identity = new();

    public FakeEntraServer()
    {
        _listener.Start();
        using (var free = new TcpListener(IPAddress.Loopback, 0))
        {
            free.Start();
            IdentityEndpoint = $"http://127.0.0.1:{((IPEndPoint)free.LocalEndpoint).Port}/token/";
        }
        _identity.Prefixes.Add(IdentityEndpoint);
        _identity.Start();
        _ = AcceptAsync();
        _ = IdentifyAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>As in an Azure App Service: IDENTITY_ENDPOINT.</summary>
    public string IdentityEndpoint { get; }

    /// <summary>One for all: Microsoft's library keeps a token for the life of the process.</summary>
    public const string Token = "fake-token-1";

    /// <summary>Tokens that came with a login.</summary>
    public ConcurrentQueue<string> Logins { get; } = [];

    /// <summary>What each token was asked for: the query of the request.</summary>
    public ConcurrentQueue<string> Requests { get; } = [];

    /// <summary>Give no token.</summary>
    public bool Refuse { get; set; }

    public ConcurrentQueue<string> Errors { get; } = [];

    public void Dispose()
    {
        _listener.Stop();
        _identity.Close();
    }

    private async Task IdentifyAsync()
    {
        try
        {
            while (true)
            {
                var context = await _identity.GetContextAsync();
                Requests.Enqueue(Uri.UnescapeDataString(context.Request.Url!.Query));
                var expires = DateTimeOffset.UtcNow.AddHours(8).ToUnixTimeSeconds();
                var body = Encoding.UTF8.GetBytes(Refuse
                    ? """{"statusCode":400,"message":"No managed identity here"}"""
                    : $$"""{"access_token":"{{Token}}","expires_on":"{{expires}}","resource":"https://database.windows.net/","token_type":"Bearer"}""");
                context.Response.StatusCode = Refuse ? 400 : 200;
                context.Response.ContentType = "application/json";
                await context.Response.OutputStream.WriteAsync(body);
                context.Response.Close();
            }
        }
        catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException) { }
    }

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
            await FakeNtlmServer.ReadAsync(stream); // PRELOGIN
            // VERSION 16.0, ENCRYPTION not supported, INSTOPT, THREADID, MARS off, FEDAUTHREQUIRED.
            await FakeNtlmServer.WriteAsync(stream, [0, 0, 31, 0, 6, 1, 0, 37, 0, 1, 2, 0, 38, 0, 1, 3, 0, 39, 0, 0, 4, 0, 39, 0, 1, 6, 0, 40, 0, 1, 0xFF, 16, 0, 0x10, 0, 0, 0, 2, 0, 0, 1]);
            await FakeNtlmServer.ReadAsync(stream); // LOGIN7
            // FEDAUTHINFO: where to get a token, and what for.
            var authority = Encoding.Unicode.GetBytes("https://login.microsoftonline.com/00000000-0000-0000-0000-000000000000");
            var resource = Encoding.Unicode.GetBytes("https://database.windows.net/");
            byte[] info = [.. Int(2), 1, .. Int(authority.Length), .. Int(22), 2, .. Int(resource.Length), .. Int(22 + authority.Length), .. authority, .. resource];
            await FakeNtlmServer.WriteAsync(stream, [0xEE, .. Int(info.Length), .. info]);
            var answer = await FakeNtlmServer.ReadAsync(stream);
            Logins.Enqueue(Encoding.Unicode.GetString(answer, 8, BinaryPrimitives.ReadInt32LittleEndian(answer.AsSpan(4))));
            var name = Encoding.Unicode.GetBytes("Fake");
            byte[] ack = [1, 0x74, 0, 0, 4, 4, .. name, 16, 0, 0x10, 0];
            // LOGINACK, FEATUREEXTACK for the token, DONE.
            await FakeNtlmServer.WriteAsync(stream, [0xAD, (byte)ack.Length, 0, .. ack, 0xAE, 2, 0, 0, 0, 0, 0xFF, 0xFD, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
            while (true)
            {
                await FakeNtlmServer.ReadAsync(stream);
                await FakeNtlmServer.WriteAsync(stream, [0x81, 1, 0, 0, 0, 0, 0, 1, 0, 0x26, 4, 0, 0xD1, 4, 3, 0, 0, 0, 0xFD, 0x10, 0, 0xC1, 0, 1, 0, 0, 0, 0, 0, 0, 0]);
            }
        }
        catch (EndOfStreamException) { }
        catch (IOException) { }
        catch (Exception e) { Errors.Enqueue(e.ToString()); }
    }

    private static byte[] Int(int value) => BitConverter.GetBytes(value);
}
