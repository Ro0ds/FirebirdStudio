using System.Data.Common;
using System.Text;
using FirebirdStudio.Application.Connections;

namespace FirebirdStudio.Infrastructure.Connections.Provider;

// Firebird keeps the BLOB locator in the stream. The result transaction must
// remain open and idle while the preview uses that locator.
internal sealed class BlobPreviewScope
{
    private const int PreviewLimit = 64 * 1024;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile bool _available;

    public BlobCell Capture(DbDataReader reader, int column)
    {
        var text = reader.GetFieldType(column) == typeof(string);
        var stream = reader.GetStream(column);
        var exportStream = reader.GetStream(column);
        BlobPreview? preview = null;
        string? exported = null;
        return new(reader.GetName(column), async token =>
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (preview is not null) return preview;
                EnsureAvailable();
                await using (stream.ConfigureAwait(false))
                    return preview = await ReadAsync(stream, text).ConfigureAwait(false);
            }
            finally { _gate.Release(); }
        }, async token =>
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (exported is not null) return exported;
                EnsureAvailable();
                await using (exportStream.ConfigureAwait(false))
                {
                    using var data = new MemoryStream();
                    await exportStream.CopyToAsync(data, CancellationToken.None).ConfigureAwait(false);
                    var bytes = data.GetBuffer();
                    var length = checked((int)data.Length);
                    return exported = text
                        ? Encoding.UTF8.GetString(bytes, 0, length)
                        : Convert.ToBase64String(bytes, 0, length);
                }
            }
            finally { _gate.Release(); }
        });
    }

    private void EnsureAvailable()
    {
        if (!_available)
            throw new InvalidOperationException("The BLOB result is no longer available. Refresh the results before exporting.");
    }

    public async Task<T> WhileBrowsingAsync<T>(Func<Task<T>> browse)
    {
        _available = true;
        try { return await browse().ConfigureAwait(false); }
        finally
        {
            _available = false;
            await _gate.WaitAsync().ConfigureAwait(false);
            _gate.Release();
        }
    }

    private static async Task<BlobPreview> ReadAsync(Stream stream, bool text)
    {
        var buffer = new byte[PreviewLimit + 1];
        var length = await stream.ReadAsync(buffer, 0, buffer.Length, CancellationToken.None).ConfigureAwait(false);
        var shown = Math.Min(length, PreviewLimit);
        var content = text ? DecodeText(buffer.AsSpan(0, shown), length > PreviewLimit) :
            string.Join(Environment.NewLine, Enumerable.Range(0, (shown + 15) / 16)
                .Select(line => Convert.ToHexString(buffer, line * 16, Math.Min(16, shown - line * 16))));
        return new(content, length > PreviewLimit);
    }

    private static string DecodeText(ReadOnlySpan<byte> bytes, bool truncated)
    {
        if (!truncated) return Encoding.UTF8.GetString(bytes);
        var chars = new char[bytes.Length];
        var length = Encoding.UTF8.GetDecoder().GetChars(bytes, chars, flush: false);
        return new string(chars, 0, length);
    }
}
