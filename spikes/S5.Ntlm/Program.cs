using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using MeowQuery.Integration.Tests;
using Microsoft.Data.SqlClient;
using Microsoft.Win32.SafeHandles;

if (args.Length == 3) return await RealAsync(args[0], args[1], args[2]);

using var server = new FakeNtlmServer();
using var alice = LogOn("CORP", "alice", "wrong-1");
using var bob = LogOn("OTHER", "bob", "wrong-2");
Console.WriteLine($"process  {WindowsIdentity.GetCurrent().Name}  {WindowsIdentity.GetCurrent().User}");
foreach (var token in new[] { alice, bob })
    WindowsIdentity.RunImpersonated(token, () => Console.WriteLine($"token    {WindowsIdentity.GetCurrent().Name}  {WindowsIdentity.GetCurrent().User}"));

await StepAsync("sync open, then async open, no pool", async () =>
{
    WindowsIdentity.RunImpersonated(alice, () => { using var c = new SqlConnection(Text("one", pooling: false)); c.Open(); });
    await OpenAsync(bob, Text("one", pooling: false));
    Console.WriteLine($"  after the await: {WindowsIdentity.GetCurrent().ImpersonationLevel}");
});
await StepAsync("SAME connection string, pooled: alice, then bob", async () =>
{
    await OpenAsync(alice, Text("shared"));
    await OpenAsync(bob, Text("shared"));
});
await StepAsync("SAME connection string, pooled: alice, then no impersonation", async () =>
{
    await OpenAsync(alice, Text("shared2"));
    await using var c = new SqlConnection(Text("shared2"));
    await c.OpenAsync();
});
await StepAsync("a connection string for each source, 20 opens at once each, pool of 3", async () =>
{
    await Task.WhenAll(Enumerable.Range(0, 40).Select(i => OpenAsync(i % 2 == 0 ? alice : bob, Text(i % 2 == 0 ? "for-alice" : "for-bob"), hold: 20)));
});
await StepAsync("the same again after ClearAllPools, opened from Task.Run", async () =>
{
    SqlConnection.ClearAllPools();
    await Task.WhenAll(Enumerable.Range(0, 40).Select(i => Task.Run(() => OpenAsync(i % 2 == 0 ? alice : bob, Text(i % 2 == 0 ? "for-alice" : "for-bob"), hold: 20))));
});
foreach (var error in server.Errors) Console.WriteLine("SERVER " + error);
return 0;

string Text(string app, bool pooling = true) =>
    $"Server=127.0.0.1,{server.Port};Integrated Security=true;Encrypt=false;Connect Timeout=10;Max Pool Size=3;Application Name={app};Pooling={pooling}";

async Task StepAsync(string name, Func<Task> run)
{
    Console.WriteLine($"\n{name}");
    server.Logins.Clear();
    try { await run(); }
    catch (Exception e) { Console.WriteLine($"  {e.GetType().Name}: {e.Message}"); }
    foreach (var g in server.Logins.GroupBy(l => l)) Console.WriteLine($"  login x{g.Count()}: app {g.Key.App}, account {g.Key.Account}, {g.Key.Wrapping}");
}

static Task OpenAsync(SafeAccessTokenHandle token, string text, int hold = 0) => WindowsIdentity.RunImpersonatedAsync(token, async () =>
{
    await using var connection = new SqlConnection(text);
    await connection.OpenAsync();
    if (hold > 0) await Task.Delay(hold);
});

static SafeAccessTokenHandle LogOn(string domain, string user, string password) =>
    Native.LogonUser(user, domain, password, 9 /* NEW_CREDENTIALS */, 3 /* WINNT50 */, out var token) ? token : throw new Win32Exception();

static async Task<int> RealAsync(string host, string database, string account)
{
    var slash = account.IndexOf('\\');
    if (slash <= 0) { Console.WriteLine(@"The account must be DOMAIN\user."); return 2; }
    Console.Write($"Password of {account}: ");
    var password = new StringBuilder();
    while (Console.ReadKey(intercept: true) is { Key: not ConsoleKey.Enter } key)
        if (key.Key == ConsoleKey.Backspace) { if (password.Length > 0) password.Length--; }
        else if (key.KeyChar != 0) password.Append(key.KeyChar);
    Console.WriteLine();
    using var token = LogOn(account[..slash], account[(slash + 1)..], password.ToString());
    // One try first: a wrong password counts towards the domain's lockout, so it must not be tried many times at once.
    foreach (var trust in new[] { false, true })
    {
        var text = new SqlConnectionStringBuilder
        {
            DataSource = host, InitialCatalog = database, IntegratedSecurity = true, Encrypt = SqlConnectionEncryptOption.Mandatory,
            TrustServerCertificate = trust, ConnectTimeout = 15, ApplicationName = "MeowQuery spike", MaxPoolSize = 3,
        }.ConnectionString;
        var watch = Stopwatch.StartNew();
        try
        {
            Console.WriteLine($"trustServerCertificate={trust}: {await WhoAsync(text)}, {watch.ElapsedMilliseconds} ms");
            watch.Restart();
            var all = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => WhoAsync(text)));
            Console.WriteLine($"12 at once on a pool of 3: {string.Join(" | ", all.Distinct())}, {watch.ElapsedMilliseconds} ms");
            return 0;
        }
        catch (SqlException e)
        {
            Console.WriteLine($"trustServerCertificate={trust}: failed after {watch.ElapsedMilliseconds} ms, error {e.Number}: {e.Message}");
            // Only a certificate that isn't trusted is worth a second try: it fails before the login.
            if (e.Number != -2146893019) return 1;
        }
    }
    return 1;

    async Task<string> WhoAsync(string text) => await WindowsIdentity.RunImpersonatedAsync(token, async () =>
    {
        await using var connection = new SqlConnection(text);
        await connection.OpenAsync();
        await using var command = new SqlCommand("SELECT CONCAT(SUSER_SNAME(), ', ', CAST(CONNECTIONPROPERTY('auth_scheme') AS nvarchar(40)), ', version ', CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(40)))", connection);
        return (string)(await command.ExecuteScalarAsync())!;
    });
}

internal static class Native
{
    [DllImport("advapi32.dll", EntryPoint = "LogonUserW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool LogonUser(string user, string domain, string password, int type, int provider, out SafeAccessTokenHandle token);
}
