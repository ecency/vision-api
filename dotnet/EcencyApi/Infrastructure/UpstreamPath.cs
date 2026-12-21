using System.Runtime.CompilerServices;
using System.Text;

namespace EcencyApi.Infrastructure;

/// <summary>
/// An upstream endpoint written as an interpolated string. Every value in it stays one
/// value: a single path segment, or one query value. An endpoint with a value that
/// would not has no <see cref="Value"/>, and the caller answers 400.
/// </summary>
[InterpolatedStringHandler]
public struct UpstreamPath
{
    private readonly StringBuilder _text;
    private bool _inQuery;
    private bool _invalid;

    public UpstreamPath(int literalLength, int formattedCount)
    {
        _text = new StringBuilder(literalLength + formattedCount * 16);
        _inQuery = false;
        _invalid = false;
    }

    public void AppendLiteral(string literal)
    {
        _text.Append(literal);
        _inQuery |= literal.Contains('?');
    }

    public void AppendFormatted<T>(T value)
    {
        var text = value?.ToString() ?? "";
        _invalid |= text.Any(char.IsControl) || (_inQuery
            ? text.AsSpan().IndexOfAny("#&") >= 0
            : text is "" or "." or ".." || text.Any(char.IsWhiteSpace) || text.AsSpan().IndexOfAny("/\\?#%") >= 0);
        _text.Append(text);
    }

    public readonly string? Value => _invalid ? null : _text.ToString();
}
