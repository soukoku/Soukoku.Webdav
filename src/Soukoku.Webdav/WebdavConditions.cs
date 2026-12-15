using Microsoft.Net.Http.Headers;

namespace Soukoku.Webdav;

internal sealed record DavCondition(string Value, bool IsETag, bool Negated);
internal sealed record DavConditionList(string? Href, IReadOnlyList<DavCondition> Conditions);

internal static class WebdavConditions
{
    public static IReadOnlyList<DavConditionList> Parse(string header)
    {
        if (header.Length == 0)
            return [];
        return new Parser(header).Parse();
    }

    private sealed class Parser(string text)
    {
        private int position;

        public IReadOnlyList<DavConditionList> Parse()
        {
            var result = new List<DavConditionList>();
            SkipSpace();
            var tagged = Peek('<');
            while (position < text.Length)
            {
                string? href = null;
                if (tagged)
                {
                    href = ReadDelimited('<', '>');
                    if (!(href.StartsWith('/') && !href.StartsWith("//")) &&
                        !Uri.TryCreate(href, UriKind.Absolute, out _))
                        Invalid();
                    SkipSpace();
                }
                var count = 0;
                while (Peek('('))
                {
                    position++;
                    SkipSpace();
                    var conditions = new List<DavCondition>();
                    while (!Peek(')'))
                    {
                        var negated = false;
                        if (text.AsSpan(position).StartsWith("Not", StringComparison.Ordinal))
                        {
                            position += 3;
                            if (position == text.Length || !char.IsWhiteSpace(text[position]))
                                Invalid();
                            negated = true;
                            SkipSpace();
                        }
                        var isETag = Peek('[');
                        var value = isETag ? ReadDelimited('[', ']') : ReadDelimited('<', '>');
                        if (isETag ? !EntityTagHeaderValue.TryParse(value, out _) :
                            !Uri.TryCreate(value, UriKind.Absolute, out _))
                            Invalid();
                        conditions.Add(new DavCondition(value, isETag, negated));
                        SkipSpace();
                    }
                    if (conditions.Count == 0)
                        Invalid();
                    position++;
                    result.Add(new DavConditionList(href, conditions));
                    count++;
                    SkipSpace();
                }
                if (count == 0 || !tagged && position != text.Length)
                    Invalid();
            }
            if (result.Count == 0)
                Invalid();
            return result;
        }

        private bool Peek(char value) => position < text.Length && text[position] == value;

        private string ReadDelimited(char start, char end)
        {
            if (!Peek(start))
                Invalid();
            var begin = ++position;
            while (position < text.Length && text[position] != end)
                position++;
            if (position == text.Length || begin == position)
                Invalid();
            var result = text[begin..position++];
            return result;
        }

        private void SkipSpace()
        {
            while (position < text.Length && char.IsWhiteSpace(text[position]))
                position++;
        }

        private static void Invalid() => throw new WebdavException(400, "Malformed WebDAV If header.");
    }
}
