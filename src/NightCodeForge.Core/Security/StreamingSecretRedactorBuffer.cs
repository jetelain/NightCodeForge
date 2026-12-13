using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;

namespace NightCodeForge.Core.Security;

/// <summary>
/// Bounded sliding-window buffer for streaming 1–4 character token deltas (<c>ThinkingDelta</c> / <c>MessageDelta</c>).
/// Holds back only trailing prefixes that may form a split secret across delta boundaries while flushing safe prose immediately.
/// </summary>
public sealed partial class StreamingSecretRedactorBuffer
{
    public const int DefaultMaxBufferChars = 512;
    public const int MaxLongTokenBufferChars = 2048;
    public const int MaxPemBlockBufferChars = 4096;

    private const string PemBeginMarker = "-----BEGIN ";
    private const string PemEndMarker = "-----END ";

    private static readonly string[] SecretTokenPrefixes =
    [
        "sk-",
        "ghp_",
        "gho_",
        "ghu_",
        "ghs_",
        "ghr_",
        "github_pat_",
        "eyj",
        "aiza",
        "xox",
        "akia",
        "asia",
        "abia",
        "acca",
        "bearer",
        "authorization",
        "http.extraheader",
        "http://",
        "https://",
        "postgres://",
        "postgresql://",
        "mysql://",
        "mariadb://",
        "mongodb://",
        "mongodb+srv://",
        "redis://",
        "rediss://",
        "amqp://",
        "amqps://",
        "mssql://",
        "ftp://",
        "sftp://",
        ";password",
        ";pwd",
        ";accountkey",
        ";sharedaccesskey",
        ";accesskey",
        "-----begin"
    ];

    private static readonly string[] ConnectionSecretParamNames =
    [
        "password",
        "pwd",
        "accountkey",
        "sharedaccesskey",
        "accesskey"
    ];

    private static readonly string[] StandaloneEnvSecretKeys =
    [
        "API_KEY",
        "APIKEY",
        "SECRET_KEY",
        "ACCESS_TOKEN",
        "REFRESH_TOKEN",
        "AUTH_TOKEN",
        "PRIVATE_KEY",
        "CLIENT_SECRET"
    ];

    private static readonly SearchValues<char> ConnectionUnquotedStopChars =
        SearchValues.Create(";\"'`\r\n");

    private static readonly SearchValues<char> EnvUnquotedStopChars =
        SearchValues.Create(" \t\r\n\"'`,;)}]\\");

    private readonly ISecretRedactor _secretRedactor;
    private readonly int _maxBufferChars;
    private readonly StringBuilder _pending = new();
    private bool _atLineStart = true;
    private char _lastEmittedChar = '\n';

    public StreamingSecretRedactorBuffer(ISecretRedactor secretRedactor)
        : this(secretRedactor, DefaultMaxBufferChars)
    {
    }

    public StreamingSecretRedactorBuffer(ISecretRedactor secretRedactor, int maxBufferChars)
    {
        _secretRedactor = secretRedactor ?? throw new ArgumentNullException(nameof(secretRedactor));
        if (maxBufferChars <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBufferChars), "Maximum buffer length must be positive.");
        }

        _maxBufferChars = maxBufferChars;
    }

    public bool HasPending => _pending.Length > 0;

    [GeneratedRegex(@"^(?:[A-Z][A-Z0-9_]*_(?:KEY|APIKEY|SECRET|TOKEN|PASSWORD|PASSWD|PASS|CREDENTIAL|CREDENTIALS)|API_KEY|APIKEY|SECRET_KEY|ACCESS_TOKEN|REFRESH_TOKEN|AUTH_TOKEN|PRIVATE_KEY|CLIENT_SECRET)$", RegexOptions.CultureInvariant)]
    private static partial Regex EnvSecretKeyRegex();

    [GeneratedRegex(@"^[A-Z][A-Z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex UppercaseIdentifierRegex();

    [GeneratedRegex(@"^(?:export(?:[ \t]+(?:[A-Z][A-Z0-9_]*(?:[ \t]*(?:=.*)?)?)?)?|[A-Z][A-Z0-9_]*(?:[ \t]*(?:=.*)?)?)$", RegexOptions.CultureInvariant)]
    private static partial Regex PotentialEnvAssignmentLineRegex();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_.-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex PotentialColonKeyPrefixRegex();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_.-]*(?::[A-Za-z0-9_.-]*)+(?:[ \t]*(?:=.*)?)?$", RegexOptions.CultureInvariant)]
    private static partial Regex PotentialColonKeyLineRegex();

    /// <summary>
    /// Appends a streaming delta chunk and returns any newly finalized, redacted prefix ready for immediate emission.
    /// </summary>
    public string Append(string? chunk)
    {
        if (string.IsNullOrEmpty(chunk))
        {
            return string.Empty;
        }

        _pending.Append(chunk);

        var text = _pending.ToString();
        var activeSecrets = _secretRedactor.GetActiveSecretsSnapshot();
        int longestActiveSecret = 0;
        for (int i = 0; i < activeSecrets.Count; i++)
        {
            if (activeSecrets[i].Length > longestActiveSecret)
            {
                longestActiveSecret = activeSecrets[i].Length;
            }
        }

        var effectiveCap = Math.Max(_maxBufferChars, longestActiveSecret + 64);
        if (HasUnclosedPemBlock(text))
        {
            effectiveCap = Math.Max(effectiveCap, MaxPemBlockBufferChars);
        }
        else if (HasInFlightLongToken(text))
        {
            effectiveCap = Math.Max(effectiveCap, MaxLongTokenBufferChars);
        }

        var holdLength = ComputeHoldLength(text, activeSecrets, longestActiveSecret, _atLineStart, _lastEmittedChar, effectiveCap);

        if (holdLength > effectiveCap)
        {
            holdLength = effectiveCap;
        }

        var emitCount = text.Length - holdLength;
        if (emitCount <= 0)
        {
            return string.Empty;
        }

        var prefix = text[..emitCount];
        var remainder = text[emitCount..];

        _pending.Clear();
        _pending.Append(remainder);

        var prevChar = _lastEmittedChar;
        var wasAtLineStart = _atLineStart;
        _atLineStart = ComputeAtLineIndentOnly(wasAtLineStart, prefix);
        _lastEmittedChar = prefix[^1];
        return RedactWithLineContext(prefix, prevChar, wasAtLineStart);
    }

    /// <summary>
    /// Redacts and flushes all remaining buffered text.
    /// </summary>
    public string Flush()
    {
        if (_pending.Length == 0)
        {
            _atLineStart = true;
            _lastEmittedChar = '\n';
            return string.Empty;
        }

        var remaining = _pending.ToString();
        _pending.Clear();
        var prevChar = _lastEmittedChar;
        var wasAtLineStart = _atLineStart;
        _atLineStart = true;
        _lastEmittedChar = '\n';
        return RedactWithLineContext(remaining, prevChar, wasAtLineStart);
    }

    private static bool ComputeAtLineIndentOnly(bool wasAtLineIndentOnly, string emitted)
    {
        var lastNewline = emitted.LastIndexOf('\n');
        if (lastNewline >= 0)
        {
            for (int i = lastNewline + 1; i < emitted.Length; i++)
            {
                if (emitted[i] is not (' ' or '\t'))
                {
                    return false;
                }
            }
            return true;
        }

        if (!wasAtLineIndentOnly)
        {
            return false;
        }

        for (int i = 0; i < emitted.Length; i++)
        {
            if (emitted[i] is not (' ' or '\t'))
            {
                return false;
            }
        }
        return true;
    }

    private string RedactWithLineContext(string text, char prevChar, bool atLineIndentOnly)
    {
        if (prevChar == '\n' || text.Length == 0)
        {
            return _secretRedactor.Redact(text);
        }

        if (atLineIndentOnly)
        {
            var indentRedacted = _secretRedactor.Redact(" " + text);
            return indentRedacted.Length > 1 ? indentRedacted[1..] : string.Empty;
        }

        if (prevChar is '"' or '\'')
        {
            var quoteRedacted = _secretRedactor.Redact(string.Concat(prevChar.ToString(), text));
            return quoteRedacted.Length > 1 ? quoteRedacted[1..] : string.Empty;
        }

        const string midLineSentinel = "_ ";
        var redacted = _secretRedactor.Redact(midLineSentinel + text);
        return redacted.Length > midLineSentinel.Length ? redacted[midLineSentinel.Length..] : string.Empty;
    }

    private static bool HasUnclosedPemBlock(string text) =>
        TryFindUnclosedPemBeginIndex(text, out _);

    private static bool TryFindUnclosedPemBeginIndex(string text, out int beginIdx)
    {
        beginIdx = text.LastIndexOf(PemBeginMarker, StringComparison.Ordinal);
        if (beginIdx < 0)
        {
            return false;
        }

        var endIdx = text.IndexOf(PemEndMarker, beginIdx, StringComparison.Ordinal);
        if (endIdx < 0)
        {
            return true;
        }

        var afterEndMarker = endIdx + PemEndMarker.Length;
        var closingDashes = text.IndexOf("-----", afterEndMarker, StringComparison.Ordinal);
        return closingDashes < 0;
    }

    private static bool HasInFlightLongToken(string text)
    {
        var lastWhitespaceIdx = text.LastIndexOfAny([' ', '\t', '\r', '\n']);
        var trailingToken = lastWhitespaceIdx >= 0 ? text.AsSpan(lastWhitespaceIdx + 1) : text.AsSpan();
        while (trailingToken.Length > 0 && IsBoundaryChar(trailingToken[0]))
        {
            trailingToken = trailingToken[1..];
        }

        if (trailingToken.StartsWith("eyJ", StringComparison.Ordinal))
        {
            return true;
        }

        var lastLineIdx = text.LastIndexOfAny(['\r', '\n']);
        var currentLine = lastLineIdx >= 0 ? text.AsSpan(lastLineIdx + 1) : text.AsSpan();

        var bearerIdx = currentLine.LastIndexOf("Bearer", StringComparison.OrdinalIgnoreCase);
        if (bearerIdx >= 0 && (bearerIdx == 0 || IsBoundaryChar(currentLine[bearerIdx - 1])))
        {
            var afterBearer = currentLine[(bearerIdx + "Bearer".Length)..];
            if (afterBearer.Length > 0 && afterBearer[0] is ' ' or '\t')
            {
                var trimmedToken = afterBearer.TrimStart(" \t");
                if (trimmedToken.Length > 0 && trimmedToken.IndexOfAny(' ', '\t') < 0)
                {
                    return true;
                }
            }
        }

        var authIdx = currentLine.LastIndexOf("Authorization", StringComparison.OrdinalIgnoreCase);
        if (authIdx >= 0 && (authIdx == 0 || IsBoundaryChar(currentLine[authIdx - 1])))
        {
            var afterAuth = currentLine[(authIdx + "Authorization".Length)..].TrimStart(" \t");
            if (afterAuth.StartsWith(':'))
            {
                return true;
            }
        }

        var extraIdx = currentLine.LastIndexOf("http.extraHeader", StringComparison.OrdinalIgnoreCase);
        return extraIdx >= 0 && (extraIdx == 0 || IsBoundaryChar(currentLine[extraIdx - 1]));
    }

    private static int ComputeHoldLength(
        string text,
        IReadOnlyList<string> activeSecrets,
        int longestActiveSecret,
        bool atLineStart,
        char prevEmittedChar,
        int maxPrefixWindowCap)
    {
        int holdLength = 0;

        // 1. Hold unclosed PEM private key blocks until -----END ...----- completes
        if (TryFindUnclosedPemBeginIndex(text, out var pemBeginIdx))
        {
            holdLength = Math.Max(holdLength, text.Length - pemBeginIdx);
        }

        // 2. Hold incomplete current line if it looks like a .env/user-secrets assignment or header line
        var lastNewlineIdx = text.LastIndexOf('\n');
        if (lastNewlineIdx >= 0 || atLineStart)
        {
            var lineStart = lastNewlineIdx >= 0 ? lastNewlineIdx + 1 : 0;
            var currentLine = text[lineStart..];
            var trimmedStart = currentLine.TrimStart(' ', '\t');
            if (trimmedStart.Length > 0 &&
                (PotentialEnvAssignmentLineRegex().IsMatch(trimmedStart) ||
                 PotentialColonKeyPrefixRegex().IsMatch(trimmedStart) ||
                 PotentialColonKeyLineRegex().IsMatch(trimmedStart) ||
                 trimmedStart.StartsWith("Authorization", StringComparison.OrdinalIgnoreCase) ||
                 trimmedStart.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
                 trimmedStart.StartsWith("http.extraHeader", StringComparison.OrdinalIgnoreCase)))
            {
                holdLength = Math.Max(holdLength, currentLine.Length);
            }
        }

        // 3. Hold trailing token/phrase starting from recent whitespace/punctuation boundaries if it starts with or prefixes a known pattern
        var maxPrefixWindow = Math.Min(text.Length, maxPrefixWindowCap);
        for (int start = text.Length - maxPrefixWindow; start < text.Length; start++)
        {
            if (start > 0 && !IsBoundaryChar(text[start - 1]) && text[start] != ';')
            {
                continue;
            }

            var atLineOrQuoteStart = (start == 0 && (atLineStart || prevEmittedChar is '"' or '\'')) ||
                                     (start > 0 && text[start - 1] is '\n' or '"' or '\'');
            var suffix = text[start..];
            if (CouldBePrefixOrIncompleteSecret(suffix, atLineOrQuoteStart))
            {
                holdLength = Math.Max(holdLength, suffix.Length);
                break;
            }
        }

        // 4. Hold suffix matching a strict prefix of any active runtime secret (e.g. first chars of an API key)
        if (longestActiveSecret > 1)
        {
            var maxCheck = Math.Min(text.Length, longestActiveSecret - 1);
            for (int len = maxCheck; len >= 1; len--)
            {
                var tail = text.AsSpan(text.Length - len);
                for (int s = 0; s < activeSecrets.Count; s++)
                {
                    var secret = activeSecrets[s];
                    if (secret.Length > len && secret.AsSpan(0, len).Equals(tail, StringComparison.Ordinal))
                    {
                        holdLength = Math.Max(holdLength, len);
                        return holdLength;
                    }
                }
            }
        }

        return holdLength;
    }

    private static bool IsBoundaryChar(char ch) =>
        char.IsWhiteSpace(ch) || ch is '"' or '\'' or '`' or '(' or '[' or '{' or ',' or ';' or '=' or '<' or ':';

    private static bool CouldBePrefixOrIncompleteSecret(string suffix, bool atLineOrQuoteStart)
    {
        if (IsIncompleteSemicolonConnectionSecret(suffix) ||
            IsIncompleteLeadingConnectionSecret(suffix, atLineOrQuoteStart) ||
            IsIncompleteInlineEnvAssignment(suffix))
        {
            return true;
        }

        // Note: if a trailing whitespace ends a short token that didn't match a secret, don't hold across spaces
        // unless it's a multi-token prefix like Bearer / Authorization / PEM.
        var hasWhitespace = suffix.IndexOfAny([' ', '\t', '\r', '\n']) >= 0;

        foreach (var prefix in SecretTokenPrefixes)
        {
            if (suffix.Length < prefix.Length)
            {
                if (prefix.StartsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            else if (suffix.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                if (prefix is ";password" or ";pwd" or ";accountkey" or ";sharedaccesskey" or ";accesskey")
                {
                    if (suffix.Length == 1 || suffix.IndexOfAny([';', '"', '\'', '\r', '\n'], 1) < 0)
                    {
                        return true;
                    }

                    continue;
                }

                if (prefix is "authorization" or "http.extraheader")
                {
                    if (suffix.IndexOfAny(['\r', '\n']) < 0)
                    {
                        return true;
                    }

                    continue;
                }

                if (prefix == "bearer")
                {
                    if (suffix.IndexOfAny(['\r', '\n']) >= 0)
                    {
                        continue;
                    }

                    int idx = "bearer".Length;
                    while (idx < suffix.Length && suffix[idx] is ' ' or '\t')
                    {
                        idx++;
                    }

                    if (idx == suffix.Length)
                    {
                        return true;
                    }

                    var hasSpaceAfterToken = suffix.AsSpan(idx).IndexOfAny(' ', '\t') >= 0;
                    if (!hasSpaceAfterToken)
                    {
                        return true;
                    }

                    continue;
                }

                if (!hasWhitespace || prefix == "-----begin")
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsIncompleteSemicolonConnectionSecret(string suffix)
    {
        if (suffix.Length == 0 || suffix[0] != ';')
        {
            return false;
        }

        int i = 1;
        while (i < suffix.Length && suffix[i] is ' ' or '\t')
        {
            i++;
        }

        if (i == suffix.Length)
        {
            return true;
        }

        var afterSpace = suffix.AsSpan(i);
        var eqIdx = afterSpace.IndexOf('=');
        if (eqIdx < 0)
        {
            var trimmed = afterSpace.TrimEnd(" \t");
            foreach (var param in ConnectionSecretParamNames)
            {
                if (afterSpace.Length < param.Length &&
                    param.AsSpan().StartsWith(afterSpace, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (trimmed.Equals(param, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        var paramName = afterSpace[..eqIdx].Trim();
        var matchesParam = false;
        foreach (var param in ConnectionSecretParamNames)
        {
            if (paramName.Equals(param, StringComparison.OrdinalIgnoreCase))
            {
                matchesParam = true;
                break;
            }
        }

        if (!matchesParam)
        {
            return false;
        }

        var val = afterSpace[(eqIdx + 1)..].TrimStart(" \t");
        if (val.Length == 0)
        {
            return true;
        }

        if (val.StartsWith("\\\"", StringComparison.Ordinal))
        {
            return !HasClosingJsonEscapedQuote(val[2..]);
        }

        if (val[0] == '"')
        {
            return val[1..].IndexOfAny('"', '\r', '\n') < 0;
        }

        if (val[0] == '\'')
        {
            return val[1..].IndexOfAny('\'', '\r', '\n') < 0;
        }

        return val.IndexOfAny(ConnectionUnquotedStopChars) < 0 &&
               !val.Contains("\\\"", StringComparison.Ordinal);
    }

    private static bool IsIncompleteLeadingConnectionSecret(string suffix, bool atLineOrQuoteStart)
    {
        if (!atLineOrQuoteStart || suffix.Length == 0)
        {
            return false;
        }

        int i = 0;
        while (i < suffix.Length && suffix[i] is ' ' or '\t')
        {
            i++;
        }

        if (i == suffix.Length)
        {
            return false;
        }

        var afterSpace = suffix.AsSpan(i);
        var eqIdx = afterSpace.IndexOf('=');
        if (eqIdx < 0)
        {
            var trimmed = afterSpace.TrimEnd(" \t");
            foreach (var param in ConnectionSecretParamNames)
            {
                if (afterSpace.Length < param.Length &&
                    param.AsSpan().StartsWith(afterSpace, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (trimmed.Equals(param, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        var paramName = afterSpace[..eqIdx].Trim();
        var matchesParam = false;
        foreach (var param in ConnectionSecretParamNames)
        {
            if (paramName.Equals(param, StringComparison.OrdinalIgnoreCase))
            {
                matchesParam = true;
                break;
            }
        }

        if (!matchesParam)
        {
            return false;
        }

        var val = afterSpace[(eqIdx + 1)..].TrimStart(" \t");
        if (val.Length == 0)
        {
            return true;
        }

        ReadOnlySpan<char> afterVal;
        if (val.StartsWith("\\\"", StringComparison.Ordinal))
        {
            if (!TryFindClosingJsonEscapedQuoteIndex(val[2..], out var closeIdx))
            {
                return true;
            }

            afterVal = val[(2 + closeIdx + 2)..];
        }
        else if (val[0] == '"')
        {
            var closeIdx = val[1..].IndexOfAny('"', '\r', '\n');
            if (closeIdx < 0)
            {
                return true;
            }

            if (val[1 + closeIdx] != '"')
            {
                return false;
            }

            afterVal = val[(1 + closeIdx + 1)..];
        }
        else if (val[0] == '\'')
        {
            var closeIdx = val[1..].IndexOfAny('\'', '\r', '\n');
            if (closeIdx < 0)
            {
                return true;
            }

            if (val[1 + closeIdx] != '\'')
            {
                return false;
            }

            afterVal = val[(1 + closeIdx + 1)..];
        }
        else
        {
            var stopIdx = val.IndexOfAny(ConnectionUnquotedStopChars);
            var escapedQuoteIdx = val.IndexOf("\\\"", StringComparison.Ordinal);
            if (escapedQuoteIdx >= 0 && (stopIdx < 0 || escapedQuoteIdx < stopIdx))
            {
                return false;
            }

            if (stopIdx < 0)
            {
                return true;
            }

            if (val[stopIdx] != ';')
            {
                return false;
            }

            afterVal = val[stopIdx..];
        }

        if (afterVal.Length == 0)
        {
            return true;
        }

        if (afterVal[0] != ';')
        {
            return false;
        }

        int j = 1;
        while (j < afterVal.Length && afterVal[j] is ' ' or '\t')
        {
            j++;
        }

        if (j == afterVal.Length)
        {
            return true;
        }

        var firstKeyChar = afterVal[j];
        if (!char.IsAsciiLetter(firstKeyChar))
        {
            return false;
        }

        j++;
        while (j < afterVal.Length && (char.IsAsciiLetterOrDigit(afterVal[j]) || afterVal[j] is ' ' or '_' or '-'))
        {
            j++;
        }

        return j == afterVal.Length;
    }

    private static bool TryFindClosingJsonEscapedQuoteIndex(ReadOnlySpan<char> span, out int index)
    {
        for (int i = 0; i < span.Length; i++)
        {
            var ch = span[i];
            if (ch is '\r' or '\n')
            {
                index = -1;
                return false;
            }

            if (ch == '\\')
            {
                if (i + 1 >= span.Length)
                {
                    index = -1;
                    return false;
                }

                if (span[i + 1] == '"')
                {
                    index = i;
                    return true;
                }

                i++;
            }
            else if (ch == '"')
            {
                index = -1;
                return false;
            }
        }

        index = -1;
        return false;
    }

    private static bool IsIncompleteInlineEnvAssignment(string suffix)
    {
        if (suffix.Length == 0)
        {
            return false;
        }

        ReadOnlySpan<char> rest = suffix.AsSpan();
        if (rest.StartsWith("export", StringComparison.Ordinal))
        {
            if (rest.Length == "export".Length)
            {
                return true;
            }

            if (rest["export".Length] is ' ' or '\t')
            {
                rest = rest["export".Length..].TrimStart(" \t");
                if (rest.Length == 0)
                {
                    return true;
                }
            }
        }
        else if (rest.Length < "export".Length &&
                 "export".AsSpan().StartsWith(rest, StringComparison.Ordinal))
        {
            return true;
        }

        var eqIdx = rest.IndexOf('=');
        if (eqIdx < 0)
        {
            if (!UppercaseIdentifierRegex().IsMatch(rest))
            {
                return false;
            }

            if (rest.Contains('_'))
            {
                return true;
            }

            foreach (var key in StandaloneEnvSecretKeys)
            {
                if (key.AsSpan().StartsWith(rest, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        var keySpan = rest[..eqIdx];
        if (!EnvSecretKeyRegex().IsMatch(keySpan))
        {
            return false;
        }

        var val = rest[(eqIdx + 1)..];
        if (val.Length == 0)
        {
            return true;
        }

        if (val.StartsWith("\\\"", StringComparison.Ordinal))
        {
            return !HasClosingJsonEscapedQuote(val[2..]);
        }

        if (val[0] == '"')
        {
            return val[1..].IndexOfAny('"', '\r', '\n') < 0;
        }

        if (val[0] == '\'')
        {
            return val[1..].IndexOfAny('\'', '\r', '\n') < 0;
        }

        return val.IndexOfAny(EnvUnquotedStopChars) < 0;
    }

    private static bool HasClosingJsonEscapedQuote(ReadOnlySpan<char> span) =>
        TryFindClosingJsonEscapedQuoteIndex(span, out _);
}
