using System.Diagnostics;
using System.Globalization;
using System.Text;
using FirebirdStudio.Core.Connections;

namespace FirebirdStudio.Infrastructure.Connections;

public static class FirebirdIsqlRunner
{
    public static async Task<int> ExecuteAsync(
        string executable, ConnectionProfile profile, string password, string scriptFile,
        Func<string, bool, Task> reportOutput, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable))
            throw new FileNotFoundException("Configure the full path to the Firebird isql executable.", executable);
        if (!Path.IsPathFullyQualified(scriptFile) || !File.Exists(scriptFile))
            throw new FileNotFoundException("The SQL script must be a local file.", scriptFile);

        var isEmbedded = profile.ServerType == ConnectionServerType.Embedded;
        var host = profile.Host;
        if (!isEmbedded && host.Contains(':') && !host.StartsWith('['))
            host = $"[{host}]";
        var target = isEmbedded ? profile.Database : $"{host}/{profile.Port}:{profile.Database}";
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(scriptFile)!
        };
        if (profile.CharacterSet.Equals("UTF8", StringComparison.OrdinalIgnoreCase))
            start.StandardOutputEncoding = start.StandardErrorEncoding = Encoding.UTF8;
        foreach (var argument in new[]
        {
            "-bail", "-quiet", "-user", profile.UserName, "-charset", profile.CharacterSet,
            "-sql_dialect", profile.SqlDialect.ToString(CultureInfo.InvariantCulture), "-input", scriptFile
        })
            start.ArgumentList.Add(argument);
        if (!string.IsNullOrWhiteSpace(profile.Role))
        {
            start.ArgumentList.Add("-role");
            start.ArgumentList.Add(profile.Role);
        }
        start.ArgumentList.Add(target);

        // Set the password for this child only. It never appears in the process arguments.
        start.Environment.Remove("ISC_USER");
        start.Environment["ISC_PASSWORD"] = password;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start Firebird isql.");
        start.Environment.Remove("ISC_PASSWORD");
        using var cancellation = cancellationToken.Register(static state => StopProcess((Process)state!), process);
        process.StandardInput.Close();
        var stdout = DrainAsync(process.StandardOutput, isError: false);
        var stderr = DrainAsync(process.StandardError, isError: true);
        await Task.WhenAll(process.WaitForExitAsync(), stdout, stderr).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return process.ExitCode;

        async Task DrainAsync(StreamReader reader, bool isError)
        {
            var buffer = new char[4096];
            int count;
            while ((count = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) > 0)
            {
                try { await reportOutput(new string(buffer, 0, count), isError).ConfigureAwait(false); }
                catch
                {
                    StopProcess(process);
                    throw;
                }
            }
        }
    }

    private static void StopProcess(Process process)
    {
        try { process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { } // The process already exited.
    }
}
