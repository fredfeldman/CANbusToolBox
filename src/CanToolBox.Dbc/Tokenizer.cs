using System.Text;

namespace CanToolBox.Dbc;

internal enum TokenKind
{
    Identifier,
    Number,
    String,
    Punctuation,
    End,
}

/// <param name="Column">1-based; statements start in column 1, signal lines are indented.</param>
internal readonly record struct Token(TokenKind Kind, string Text, int Line, int Column)
{
    public override string ToString() => $"{Kind} '{Text}' at {Line}:{Column}";
}

internal static class Tokenizer
{
    public static List<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        int i = 0;
        int line = 1;
        int lineStart = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == '\n')
            {
                i++;
                line++;
                lineStart = i;
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                while (i < text.Length && text[i] != '\n') i++;
                continue;
            }

            if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                // A block comment (LDF files have them); keep counting lines through it.
                i += 2;
                while (i < text.Length && !(text[i] == '*' && i + 1 < text.Length && text[i + 1] == '/'))
                {
                    if (text[i] == '\n')
                    {
                        line++;
                        lineStart = i + 1;
                    }

                    i++;
                }

                i += 2;
                continue;
            }

            int column = i - lineStart + 1;
            int tokenLine = line;
            if (c == '"')
            {
                var sb = new StringBuilder();
                i++;
                while (i < text.Length && text[i] != '"')
                {
                    if (text[i] == '\\' && i + 1 < text.Length && text[i + 1] is '"' or '\\')
                    {
                        i++;
                    }

                    if (text[i] == '\n')
                    {
                        line++;
                        lineStart = i + 1;
                    }

                    if (text[i] != '\r') sb.Append(text[i]);
                    i++;
                }

                i++; // closing quote
                tokens.Add(new Token(TokenKind.String, sb.ToString(), tokenLine, column));
                continue;
            }

            if (char.IsAsciiLetter(c) || c == '_')
            {
                int start = i;
                while (i < text.Length && (char.IsAsciiLetterOrDigit(text[i]) || text[i] == '_')) i++;
                tokens.Add(new Token(TokenKind.Identifier, text[start..i], tokenLine, column));
                continue;
            }

            if (c == '0' && i + 2 < text.Length && text[i + 1] is 'x' or 'X' && char.IsAsciiHexDigit(text[i + 2]))
            {
                int start = i;
                i += 2;
                while (i < text.Length && char.IsAsciiHexDigit(text[i])) i++;
                tokens.Add(new Token(TokenKind.Number, text[start..i], tokenLine, column));
                continue;
            }

            if (IsNumberStart(text, i))
            {
                int start = i;
                if (text[i] is '-' or '+') i++;
                while (i < text.Length && (char.IsAsciiDigit(text[i]) || text[i] == '.')) i++;
                if (i < text.Length && text[i] is 'e' or 'E' && i + 1 < text.Length
                    && (char.IsAsciiDigit(text[i + 1]) || (text[i + 1] is '-' or '+' && i + 2 < text.Length && char.IsAsciiDigit(text[i + 2]))))
                {
                    i += 2;
                    while (i < text.Length && char.IsAsciiDigit(text[i])) i++;
                }

                tokens.Add(new Token(TokenKind.Number, text[start..i], tokenLine, column));
                continue;
            }

            tokens.Add(new Token(TokenKind.Punctuation, c.ToString(), tokenLine, column));
            i++;
        }

        tokens.Add(new Token(TokenKind.End, string.Empty, line + 1, 1));
        return tokens;
    }

    private static bool IsNumberStart(string text, int i)
    {
        char c = text[i];
        if (char.IsAsciiDigit(c)) return true;
        bool DigitAfter(int at) => at < text.Length && (char.IsAsciiDigit(text[at]) || (text[at] == '.' && at + 1 < text.Length && char.IsAsciiDigit(text[at + 1])));
        if (c == '.') return DigitAfter(i + 1) && char.IsAsciiDigit(text[i + 1]);
        return c is '-' or '+' && DigitAfter(i + 1);
    }
}
