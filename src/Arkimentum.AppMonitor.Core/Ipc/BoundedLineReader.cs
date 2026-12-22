using System.Text;

namespace Arkimentum.AppMonitor.Ipc;

/// <summary>
/// Reads newline-terminated messages like <see cref="TextReader.ReadLineAsync(CancellationToken)"/>, but refuses a line that
/// grows past a limit: ReadLineAsync buffers whatever arrives until a newline does, in the memory of the service.
/// </summary>
internal sealed class BoundedLineReader(TextReader reader, int maxLineChars)
{
    private readonly char[] _buffer = new char[16 * 1024];
    private int _position, _length;

    /// <summary>The next line without its terminator, or null at the end of the stream.</summary>
    /// <exception cref="InvalidDataException">The line is longer than the limit.</exception>
    public async Task<string?> ReadLineAsync(CancellationToken ct)
    {
        StringBuilder? pending = null;
        while (true)
        {
            if (_position == _length)
            {
                _position = 0;
                _length = await reader.ReadAsync(_buffer.AsMemory(), ct).ConfigureAwait(false);
                if (_length == 0) return pending is { Length: > 0 } ? Finish(pending) : null;
            }
            var newline = Array.IndexOf(_buffer, '\n', _position, _length - _position);
            var take = (newline >= 0 ? newline : _length) - _position;
            pending ??= new StringBuilder(take);
            if (pending.Length + take > maxLineChars) throw new InvalidDataException($"A message is longer than {maxLineChars} characters");
            pending.Append(_buffer, _position, take);
            _position += take;
            if (newline < 0) continue;
            _position++;
            return Finish(pending);
        }
    }

    private static string Finish(StringBuilder line)
    {
        if (line.Length > 0 && line[^1] == '\r') line.Length--;
        return line.ToString();
    }
}
