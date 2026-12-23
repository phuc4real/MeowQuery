using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using MeowQuery.Core;
using MeowQuery.Core.Configuration;
using Microsoft.Data.SqlClient;
using Microsoft.Win32.SafeHandles;

namespace MeowQuery.Connectors.SqlServer;

/// <summary>Opens the connections of an <c>ntlm</c> source with its domain account, from a machine outside the domain (FR-1.6), as
/// <c>runas /netonly</c> does: the account counts only towards other machines. The token lives as long as the process.</summary>
internal sealed class DomainLogin(SourceConfig source)
{
    /// <summary>"The login is from an untrusted domain": what a wrong password or an unknown account or domain gives.</summary>
    private const int UntrustedDomain = 18452;

    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(5);
    private readonly SemaphoreSlim _first = new(1);
    private SafeAccessTokenHandle? _token;
    private volatile bool _accepted;
    private long _refusedAt;

    public static bool IsRefused(Exception e) => e is SqlException { Number: UntrustedDomain };

    /// <summary>A refused password counts towards the domain's lockout, and an agent tries again and again. So until a login
    /// works they go one at a time, and after a refused one the next waits.</summary>
    public async Task OpenAsync(SqlConnection connection, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException(); // the config loader refuses it before
        if (_accepted)
        {
            await LogInAsync(connection, ct).ConfigureAwait(false);
            return;
        }
        await _first.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_refusedAt != 0 && RetryAfter - Stopwatch.GetElapsedTime(_refusedAt) is { Ticks: > 0 } wait)
                throw new ToolException(ErrorCodes.SourceUnavailable, $"Source '{source.Id}' refused the login of {source.Domain}\\{source.User} before. It is not tried again for {Math.Ceiling(wait.TotalMinutes)} min, because more tries could lock the account out. Check Domain, User and Password, then restart MeowQuery.");
            await LogInAsync(connection, ct).ConfigureAwait(false);
        }
        finally
        {
            _first.Release();
        }
    }

    [SupportedOSPlatform("windows")]
    private async Task LogInAsync(SqlConnection connection, CancellationToken ct)
    {
        try
        {
            _token ??= LogOn();
            await WindowsIdentity.RunImpersonatedAsync(_token, () => connection.OpenAsync(ct)).ConfigureAwait(false);
            _accepted = true;
        }
        catch (SqlException e) when (IsRefused(e))
        {
            _refusedAt = Stopwatch.GetTimestamp();
            _accepted = false;
            throw;
        }
    }

    /// <summary>Asks no one whether the password is right: that shows when a connection opens.</summary>
    private SafeAccessTokenHandle LogOn()
    {
        const int newCredentials = 9, winNt50 = 3;
        if (LogonUser(source.User!, source.Domain!, source.Password!, newCredentials, winNt50, out var token)) return token;
        var error = new Win32Exception();
        token.Dispose();
        throw new ToolException(ErrorCodes.SourceUnavailable, $"Windows could not make a login for source '{source.Id}': {error.Message}", error);
    }

    [DllImport("advapi32.dll", EntryPoint = "LogonUserW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LogonUser(string user, string domain, string password, int type, int provider, out SafeAccessTokenHandle token);
}
