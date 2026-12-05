// Avalonia-only: no upstream counterpart, so no @port marker.

using System.IO;
using System.Text;

namespace Daqifi.Desktop.Exporter;

/// <summary>
/// Passes everything written to it on to <paramref name="inner"/>, except the first CSV record: the
/// header row that Core's <see cref="Daqifi.Core.Export.CsvExporter"/> writes before the data. The
/// export writes <see cref="CsvColumnHeaders"/> in its place (issue #805).
/// </summary>
/// <remarks>
/// <para>Core has no option for the header text, and it heads each column with the key that joins the
/// values to it. Skipping its row keeps that join and every data byte exactly as Core writes them.</para>
/// <para>The record ends at the first line feed outside double quotes, so a quoted header that holds a
/// line break cannot end it early, and the CR of a CRLF line end goes with it. Data rows are passed
/// through without being looked at: one comparison per write.</para>
/// <para>The async overloads are overridden because <see cref="TextWriter"/>'s own run each write on
/// the thread pool; Core writes each row with <c>WriteAsync(string)</c>.</para>
/// <para>It does not own <paramref name="inner"/>: disposing it does not close the file.</para>
/// </remarks>
internal sealed class HeaderSkippingWriter(TextWriter inner) : TextWriter(inner.FormatProvider)
{
    private bool _inHeader = true;
    private bool _inQuotes;

    /// <inheritdoc />
    public override Encoding Encoding => inner.Encoding;

    /// <inheritdoc />
    public override void Write(char value) => Write(new ReadOnlySpan<char>(in value));

    /// <inheritdoc />
    public override void Write(string? value) => Write(value.AsSpan());

    /// <inheritdoc />
    public override void Write(char[] buffer, int index, int count) => Write(buffer.AsSpan(index, count));

    /// <inheritdoc />
    public override void Write(ReadOnlySpan<char> buffer)
    {
        if (_inHeader)
        {
            buffer = SkipHeader(buffer);
        }

        if (!buffer.IsEmpty)
        {
            inner.Write(buffer);
        }
    }

    /// <inheritdoc />
    public override Task WriteAsync(char value)
    {
        if (!_inHeader)
        {
            return inner.WriteAsync(value);
        }

        Write(value);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public override Task WriteAsync(string? value)
    {
        if (!_inHeader)
        {
            return inner.WriteAsync(value);
        }

        Write(value);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public override Task WriteAsync(char[] buffer, int index, int count) =>
        WriteAsync(buffer.AsMemory(index, count));

    /// <inheritdoc />
    public override Task WriteAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default)
    {
        if (!_inHeader)
        {
            return inner.WriteAsync(buffer, cancellationToken);
        }

        Write(buffer.Span);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public override Task WriteLineAsync() => WriteAsync(CoreNewLine);

    /// <inheritdoc />
    public override void Flush() => inner.Flush();

    /// <inheritdoc />
    public override Task FlushAsync() => inner.FlushAsync();

    /// <summary>
    /// Drops the header characters at the start of <paramref name="buffer"/> and returns the rest,
    /// which is empty while the header has not ended.
    /// </summary>
    private ReadOnlySpan<char> SkipHeader(ReadOnlySpan<char> buffer)
    {
        for (var i = 0; i < buffer.Length; i++)
        {
            switch (buffer[i])
            {
                case '"':
                    // An escaped quote ("") toggles twice, so it leaves the state as it was.
                    _inQuotes = !_inQuotes;
                    break;
                case '\n' when !_inQuotes:
                    _inHeader = false;
                    return buffer[(i + 1)..];
            }
        }

        return ReadOnlySpan<char>.Empty;
    }
}
