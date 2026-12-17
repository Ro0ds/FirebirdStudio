using System.Collections.Concurrent;
using System.Data.Common;
using System.Reflection;
using System.Runtime.Loader;
using FirebirdSql.Data.FirebirdClient;

namespace FirebirdStudio.Infrastructure.Connections;

internal static class FirebirdDbConnectionFactory
{
    private const string ProviderResource = "FirebirdStudio.FirebirdClient.dll";
    private static readonly ConcurrentDictionary<string, Lazy<Type>> EmbeddedProviders = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private static readonly object NativeSearchPathLock = new();

    public static DbConnection Create(string connectionString)
    {
        var options = new FbConnectionStringBuilder(connectionString);
        if (options.ServerType != FbServerType.Embedded)
            return new FbConnection(connectionString);

        return (DbConnection)Activator.CreateInstance(GetEmbeddedProvider(options.ClientLibrary), connectionString)!;
    }

    internal static Assembly GetEmbeddedProviderAssembly(string library) => GetEmbeddedProvider(library).Assembly;

    private static Type GetEmbeddedProvider(string library) => EmbeddedProviders.GetOrAdd(library,
        path => new Lazy<Type>(() => LoadEmbeddedProvider(path))).Value;

    public static async Task<string?> ReadCommandPlanAsync(DbCommand command, CancellationToken cancellationToken)
    {
        try
        {
            if (command is FbCommand serverCommand)
                return await serverCommand.GetCommandPlanAsync(cancellationToken).ConfigureAwait(false);

            // Embedded commands come from an isolated copy of the same provider.
            var method = command.GetType().GetMethod(nameof(FbCommand.GetCommandPlanAsync), [typeof(CancellationToken)]);
            return method?.Invoke(command, BindingFlags.DoNotWrapExceptions, null, [cancellationToken], null)
                is Task<string> plan ? await plan.ConfigureAwait(false) : null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException &&
            (exception is DbException || exception.GetType().Assembly == command.GetType().Assembly))
        {
            // Plan lookup is optional. The normal execution path still owns SQL errors and cancellation.
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static Type LoadEmbeddedProvider(string library)
    {
        if (OperatingSystem.IsWindows() && Path.GetDirectoryName(library) is { Length: > 0 } directory)
        {
            lock (NativeSearchPathLock)
            {
                var current = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
                if (!current.Split(Path.PathSeparator).Contains(directory, StringComparer.OrdinalIgnoreCase))
                    Environment.SetEnvironmentVariable("PATH", directory + Path.PathSeparator + current);
            }
        }
        // The provider caches native entry-point availability by symbol name. Each library
        // needs a separate provider context so queries keep working after switching engines.
        var context = new AssemblyLoadContext($"Firebird embedded: {library}");
        using var image = typeof(FirebirdDbConnectionFactory).Assembly.GetManifestResourceStream(ProviderResource)
            ?? throw new InvalidOperationException("The embedded Firebird provider resource is missing.");
        return context.LoadFromStream(image).GetType(typeof(FbConnection).FullName!, throwOnError: true)!;
    }
}
