using System.Globalization;
using System.Text.RegularExpressions;
using MeowQuery.Core.Configuration;

namespace MeowQuery.Core.Auditing;

/// <summary>The JSONL files of the audit log (FR-11.3): a new one each day (UTC) and at the size limit, the oldest deleted. Every
/// process holds a file of its own, as two hosts may each run MeowQuery on the same directory. Not thread-safe.</summary>
public sealed partial class AuditFile(string directory, AuditRolling rolling, long maxBytes, int retained, Func<DateTimeOffset>? clock = null) : IDisposable
{
    private FileStream? _stream;
    private string? _name;

    /// <summary>Adds one line, which is with the operating system when this returns: it outlives a killed process.</summary>
    public void Append(ReadOnlySpan<byte> line)
    {
        var name = rolling == AuditRolling.Day
            ? "meowquery-audit-" + (clock?.Invoke() ?? DateTimeOffset.UtcNow).UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : "meowquery-audit";
        try
        {
            if (_stream is null || _name != name || !Fits(_stream, line.Length)) _stream = Open(name, line.Length);
            _name = name;
            _stream.Write(line);
        }
        catch
        {
            // The next line starts again, maybe on a disk that has room by then.
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        _stream?.Dispose();
        _stream = null;
    }

    private bool Fits(FileStream stream, int length) => stream.Length == 0 || stream.Length + length <= maxBytes;

    /// <summary>The first file of this name that has room and that no other process holds.</summary>
    private FileStream Open(string name, int length)
    {
        Dispose();
        // It holds SQL text, so on Unix it is the user's alone. On Windows the app-data folder already is.
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var options = new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, BufferSize = 0,
            // Others may read it meanwhile. Unix has only .NET's own lock, which None takes and which stops no reader.
            Share = OperatingSystem.IsWindows() ? FileShare.Read : FileShare.None,
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        for (var n = 0; n < retained + 1_000; n++)
        {
            var path = Path.Combine(directory, n == 0 ? $"{name}.jsonl" : $"{name}.{n}.jsonl");
            FileStream stream;
            try
            {
                stream = new FileStream(path, options);
            }
            catch (IOException) when (File.Exists(path))
            {
                continue;
            }
            if (!Fits(stream, length))
            {
                stream.Dispose();
                continue;
            }
            // From here a throw must still close the handle, or the file stays locked (spike D8).
            try
            {
                if (stream.Length > 0)
                {
                    // A process killed while it wrote leaves half a line.
                    stream.Position = stream.Length - 1;
                    if (stream.ReadByte() != '\n') stream.WriteByte((byte)'\n');
                }
                DeleteOld(path);
                return stream;
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }
        throw new IOException($"every audit file in '{directory}' is in use");
    }

    private void DeleteOld(string current)
    {
        var old = new DirectoryInfo(directory).EnumerateFiles("meowquery-audit*.jsonl")
            .Where(f => Name().IsMatch(f.Name) && !f.FullName.Equals(Path.GetFullPath(current), StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => f.LastWriteTimeUtc).ThenByDescending(f => f.Name, StringComparer.Ordinal).Skip(retained - 1).ToList();
        foreach (var file in old)
        {
            try
            {
                // Not one that another process still writes. Unix would delete it all the same.
                using (new FileStream(file.FullName, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                file.Delete();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Next time.
            }
        }
    }

    [GeneratedRegex(@"\Ameowquery-audit(-\d{4}-\d{2}-\d{2})?(\.\d+)?\.jsonl\z")]
    private static partial Regex Name();
}
