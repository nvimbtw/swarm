using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Swarm.Server.Jira;

/// <summary>
/// Converts between the Markdown agents write and Jira's Atlassian Document Format (ADF).
///
/// Supported both ways: paragraphs, headings (#–######), bullet and ordered lists (nested by
/// indentation), fenced code blocks with language, block quotes, horizontal rules, and the inline
/// marks bold, italic, strikethrough, inline code and links. Hard line breaks inside a paragraph
/// are kept. Limits: Markdown tables, images, HTML and reference-style links are sent as plain
/// text. ADF tables, panels, media, mentions, emoji, dates and smart links are rendered as readable
/// Markdown approximations; converting those back does not recreate the original ADF nodes.
/// </summary>
public static partial class AdfMarkdown
{
    // ---------- Markdown → ADF ----------

    public static JsonObject ToAdf(string markdown)
    {
        var lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        int index = 0;
        var content = ParseBlocks(lines, ref index, _ => false);
        return new JsonObject { ["type"] = "doc", ["version"] = 1, ["content"] = content };
    }

    private static JsonArray ParseBlocks(string[] lines, ref int index, Func<string, bool> stop)
    {
        var blocks = new JsonArray();
        var paragraph = new List<string>();

        void FlushParagraph()
        {
            if (paragraph.Count == 0) return;
            blocks.Add(Block("paragraph", Inline(string.Join("\n", paragraph))));
            paragraph.Clear();
        }

        while (index < lines.Length)
        {
            string line = lines[index];
            if (stop(line)) break;
            string trimmed = line.Trim();
            if (trimmed.Length == 0) { FlushParagraph(); index++; continue; }

            var fence = FenceRegex().Match(line);
            if (fence.Success)
            {
                FlushParagraph();
                string marker = fence.Groups[1].Value;
                string language = fence.Groups[2].Value.Trim();
                var code = new List<string>();
                index++;
                while (index < lines.Length && !lines[index].TrimStart().StartsWith(marker, StringComparison.Ordinal))
                    code.Add(lines[index++]);
                index++; // closing fence (or end of input)
                var node = new JsonObject { ["type"] = "codeBlock" };
                if (language.Length > 0) node["attrs"] = new JsonObject { ["language"] = language };
                string codeText = string.Join("\n", code);
                if (codeText.Length > 0) node["content"] = new JsonArray(Text(codeText));
                blocks.Add(node);
                continue;
            }

            var heading = HeadingRegex().Match(line);
            if (heading.Success)
            {
                FlushParagraph();
                var node = Block("heading", Inline(heading.Groups[2].Value.Trim()));
                node["attrs"] = new JsonObject { ["level"] = heading.Groups[1].Value.Length };
                blocks.Add(node);
                index++;
                continue;
            }

            if (RuleRegex().IsMatch(trimmed))
            {
                FlushParagraph();
                blocks.Add(new JsonObject { ["type"] = "rule" });
                index++;
                continue;
            }

            if (trimmed.StartsWith('>'))
            {
                FlushParagraph();
                var quoted = new List<string>();
                while (index < lines.Length && lines[index].TrimStart().StartsWith('>'))
                {
                    string inner = lines[index].TrimStart()[1..];
                    quoted.Add(inner.StartsWith(' ') ? inner[1..] : inner);
                    index++;
                }
                int quoteIndex = 0;
                blocks.Add(new JsonObject
                {
                    ["type"] = "blockquote",
                    ["content"] = ParseBlocks(quoted.ToArray(), ref quoteIndex, _ => false)
                });
                continue;
            }

            if (ListItemRegex().IsMatch(line))
            {
                FlushParagraph();
                blocks.Add(ParseList(lines, ref index, Indent(line)));
                continue;
            }

            // Two trailing spaces or a trailing backslash mark a hard line break.
            paragraph.Add(line.EndsWith("  ") || trimmed.EndsWith('\\') ? trimmed.TrimEnd('\\').TrimEnd() + "\u0000" : trimmed);
            index++;
        }
        FlushParagraph();
        return blocks;
    }

    private static JsonObject ParseList(string[] lines, ref int index, int indent)
    {
        bool ordered = char.IsDigit(lines[index].TrimStart()[0]);
        var list = new JsonObject { ["type"] = ordered ? "orderedList" : "bulletList" };
        if (ordered && int.TryParse(OrderedStartRegex().Match(lines[index]).Groups[1].Value, out int start) && start != 1)
            list["attrs"] = new JsonObject { ["order"] = start };
        var items = new JsonArray();
        while (index < lines.Length)
        {
            var match = ListItemRegex().Match(lines[index]);
            if (!match.Success || Indent(lines[index]) != indent ||
                char.IsDigit(lines[index].TrimStart()[0]) != ordered)
                break;
            var itemContent = new JsonArray(Block("paragraph", Inline(match.Groups[2].Value.Trim())));
            index++;
            // Continuation lines and nested lists are indented further than the marker.
            while (index < lines.Length && lines[index].Trim().Length > 0 && Indent(lines[index]) > indent)
            {
                if (ListItemRegex().IsMatch(lines[index]))
                    itemContent.Add(ParseList(lines, ref index, Indent(lines[index])));
                else
                {
                    var paragraphNode = (JsonObject)itemContent[^1]!;
                    if (paragraphNode["type"]!.GetValue<string>() == "paragraph")
                    {
                        var inline = (JsonArray)paragraphNode["content"]!;
                        inline.Add(Text(" "));
                        foreach (var node in Inline(lines[index].Trim())) inline.Add(node!.DeepClone());
                    }
                    else itemContent.Add(Block("paragraph", Inline(lines[index].Trim())));
                    index++;
                }
            }
            items.Add(new JsonObject { ["type"] = "listItem", ["content"] = itemContent });
        }
        list["content"] = items;
        return list;
    }

    private static int Indent(string line)
    {
        int count = 0;
        foreach (char c in line)
        {
            if (c == ' ') count++;
            else if (c == '\t') count += 4;
            else break;
        }
        return count;
    }

    private static JsonObject Block(string type, JsonArray content)
    {
        var node = new JsonObject { ["type"] = type };
        if (content.Count > 0) node["content"] = content;
        return node;
    }

    private static JsonObject Text(string text, JsonArray? marks = null)
    {
        var node = new JsonObject { ["type"] = "text", ["text"] = text };
        if (marks is { Count: > 0 }) node["marks"] = marks.DeepClone();
        return node;
    }

    /// <summary>Parses inline Markdown. "\n" is a soft break (a space); "\0\n" is a hard break.</summary>
    private static JsonArray Inline(string text)
    {
        var output = new JsonArray();
        ParseInline(text.Replace("\u0000\n", "\u0001").Replace('\n', ' ').Replace("\u0000", ""), [], output);
        return output;
    }

    private static void ParseInline(string text, List<JsonObject> marks, JsonArray output)
    {
        var buffer = new StringBuilder();
        void Flush()
        {
            if (buffer.Length == 0) return;
            output.Add(Text(buffer.ToString(), new JsonArray(marks.Select(mark => (JsonNode)mark.DeepClone()).ToArray())));
            buffer.Clear();
        }

        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == '\u0001') { Flush(); output.Add(new JsonObject { ["type"] = "hardBreak" }); i++; continue; }
            if (c == '\\' && i + 1 < text.Length && "\\`*_~[]()#>-+.!|".Contains(text[i + 1]))
            {
                buffer.Append(text[i + 1]);
                i += 2;
                continue;
            }
            if (c == '`')
            {
                int end = text.IndexOf('`', i + 1);
                if (end > i + 1)
                {
                    Flush();
                    output.Add(Text(text[(i + 1)..end],
                        new JsonArray(marks.Select(m => (JsonNode)m.DeepClone()).Append(new JsonObject { ["type"] = "code" }).ToArray())));
                    i = end + 1;
                    continue;
                }
            }
            if (c == '[')
            {
                var link = LinkRegex().Match(text, i);
                if (link.Success && link.Index == i)
                {
                    Flush();
                    var linkMark = new JsonObject
                    {
                        ["type"] = "link",
                        ["attrs"] = new JsonObject { ["href"] = link.Groups[2].Value }
                    };
                    ParseInline(link.Groups[1].Value, [.. marks, linkMark], output);
                    i += link.Length;
                    continue;
                }
            }
            string? delimiter = text.AsSpan(i).StartsWith("**") ? "**" : text.AsSpan(i).StartsWith("__") ? "__" :
                text.AsSpan(i).StartsWith("~~") ? "~~" : c is '*' or '_' ? c.ToString() : null;
            if (delimiter is not null && i + delimiter.Length < text.Length && !char.IsWhiteSpace(text[i + delimiter.Length])
                && (delimiter != "_" || i == 0 || !char.IsLetterOrDigit(text[i - 1])))
            {
                int end = FindClosing(text, delimiter, i + delimiter.Length);
                if (end > i + delimiter.Length)
                {
                    Flush();
                    string type = delimiter switch { "**" or "__" => "strong", "~~" => "strike", _ => "em" };
                    ParseInline(text[(i + delimiter.Length)..end], [.. marks, new JsonObject { ["type"] = type }], output);
                    i = end + delimiter.Length;
                    continue;
                }
            }
            buffer.Append(c);
            i++;
        }
        Flush();
    }

    private static int FindClosing(string text, string delimiter, int from)
    {
        for (int i = from; i <= text.Length - delimiter.Length; i++)
        {
            if (text[i] == '\\') { i++; continue; }
            if (text[i] == '`') { int end = text.IndexOf('`', i + 1); if (end > 0) { i = end; continue; } }
            if (string.CompareOrdinal(text, i, delimiter, 0, delimiter.Length) != 0) continue;
            if (char.IsWhiteSpace(text[i - 1])) continue;
            // A single "*" must not close on the first half of "**".
            if (delimiter.Length == 1 && i + 1 < text.Length && text[i + 1] == delimiter[0]) { i++; continue; }
            if (delimiter == "_" && i + 1 < text.Length && char.IsLetterOrDigit(text[i + 1])) continue;
            return i;
        }
        return -1;
    }

    // ---------- ADF → Markdown ----------

    public static string ToMarkdown(JsonElement document)
    {
        if (document.ValueKind != JsonValueKind.Object) return "";
        var output = new StringBuilder();
        WriteBlocks(document, output, "");
        return output.ToString().TrimEnd('\n');
    }

    private static void WriteBlocks(JsonElement parent, StringBuilder output, string prefix)
    {
        bool first = true;
        foreach (var block in Children(parent))
        {
            if (!first) output.Append(prefix.TrimEnd()).Append('\n');
            first = false;
            WriteBlock(block, output, prefix);
        }
    }

    private static void WriteBlock(JsonElement block, StringBuilder output, string prefix)
    {
        switch (Type(block))
        {
            case "paragraph":
                output.Append(prefix).Append(InlineMarkdown(block).Replace("\n", "\n" + prefix)).Append('\n');
                break;
            case "heading":
                int level = block.TryGetProperty("attrs", out var attrs) && attrs.TryGetProperty("level", out var l)
                    && l.ValueKind == JsonValueKind.Number ? Math.Clamp(l.GetInt32(), 1, 6) : 1;
                output.Append(prefix).Append(new string('#', level)).Append(' ').Append(InlineMarkdown(block)).Append('\n');
                break;
            case "bulletList":
            case "orderedList":
                WriteList(block, output, prefix, "");
                break;
            case "codeBlock":
                string language = block.TryGetProperty("attrs", out var codeAttrs) &&
                    JiraClient.Text(codeAttrs, "language") is { } lang ? lang : "";
                string code = string.Concat(Children(block).Select(node => JiraClient.Text(node, "text") ?? ""));
                output.Append(prefix).Append("```").Append(language).Append('\n');
                foreach (string line in code.Split('\n')) output.Append(prefix).Append(line).Append('\n');
                output.Append(prefix).Append("```\n");
                break;
            case "blockquote":
            case "panel":
                WriteBlocks(block, output, prefix + "> ");
                break;
            case "rule":
                output.Append(prefix).Append("---\n");
                break;
            case "table":
                foreach (var row in Children(block))
                {
                    var cells = Children(row).Select(cell => string.Join(" ", Children(cell).Select(InlineMarkdown)));
                    output.Append(prefix).Append("| ").Append(string.Join(" | ", cells)).Append(" |\n");
                }
                break;
            case "mediaSingle":
            case "mediaGroup":
            case "media":
                output.Append(prefix).Append("[attachment]\n");
                break;
            default:
                if (block.TryGetProperty("content", out _)) WriteBlocks(block, output, prefix);
                else if (InlineNode(block) is { Length: > 0 } inline) output.Append(prefix).Append(inline).Append('\n');
                break;
        }
    }

    private static void WriteList(JsonElement list, StringBuilder output, string prefix, string indent)
    {
        bool ordered = Type(list) == "orderedList";
        int number = ordered && list.TryGetProperty("attrs", out var attrs) && attrs.TryGetProperty("order", out var order)
            && order.ValueKind == JsonValueKind.Number ? order.GetInt32() : 1;
        foreach (var item in Children(list))
        {
            string marker = ordered ? $"{number++}. " : "- ";
            bool firstChild = true;
            foreach (var child in Children(item))
            {
                if (Type(child) is "bulletList" or "orderedList")
                    WriteList(child, output, prefix, indent + new string(' ', marker.Length));
                else
                {
                    var text = new StringBuilder();
                    WriteBlock(child, text, "");
                    string body = text.ToString().TrimEnd('\n').Replace("\n", "\n" + prefix + indent + new string(' ', marker.Length));
                    output.Append(prefix).Append(indent).Append(firstChild ? marker : new string(' ', marker.Length))
                        .Append(body).Append('\n');
                }
                firstChild = false;
            }
            if (firstChild) output.Append(prefix).Append(indent).Append(marker.TrimEnd()).Append('\n');
        }
    }

    private static string InlineMarkdown(JsonElement block) =>
        string.Concat(Children(block).Select(InlineNode));

    private static string InlineNode(JsonElement node)
    {
        JsonElement attrs = node.TryGetProperty("attrs", out var a) ? a : default;
        switch (Type(node))
        {
            case "text":
                return ApplyMarks(JiraClient.Text(node, "text") ?? "", node);
            case "hardBreak":
                return "  \n";
            case "mention":
                string mention = JiraClient.Text(attrs, "text") ?? "user";
                return mention.StartsWith('@') ? mention : "@" + mention;
            case "emoji":
                return JiraClient.Text(attrs, "text") ?? JiraClient.Text(attrs, "shortName") ?? "";
            case "inlineCard":
            case "blockCard":
                return JiraClient.Text(attrs, "url") ?? "";
            case "date":
                return JiraClient.Text(attrs, "timestamp") is { } stamp && long.TryParse(stamp, out var ms)
                    ? DateTimeOffset.FromUnixTimeMilliseconds(ms).ToString("yyyy-MM-dd") : "";
            case "status":
                return JiraClient.Text(attrs, "text") is { } status ? $"[{status}]" : "";
            default:
                return node.TryGetProperty("content", out _) ? InlineMarkdown(node) : "";
        }
    }

    private static string ApplyMarks(string text, JsonElement node)
    {
        if (!node.TryGetProperty("marks", out var marks) || marks.ValueKind != JsonValueKind.Array) return text;
        bool code = marks.EnumerateArray().Any(mark => Type(mark) == "code");
        string result = code ? "`" + text + "`" : text;
        string? href = null;
        foreach (var mark in marks.EnumerateArray())
        {
            switch (Type(mark))
            {
                case "strong": result = "**" + result + "**"; break;
                case "em": result = "*" + result + "*"; break;
                case "strike": result = "~~" + result + "~~"; break;
                case "link":
                    href = mark.TryGetProperty("attrs", out var linkAttrs) ? JiraClient.Text(linkAttrs, "href") : null;
                    break;
            }
        }
        return href is null ? result : $"[{result}]({href})";
    }

    private static IEnumerable<JsonElement> Children(JsonElement node) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty("content", out var content) &&
        content.ValueKind == JsonValueKind.Array ? content.EnumerateArray() : [];

    private static string? Type(JsonElement node) => JiraClient.Text(node, "type");

    [GeneratedRegex(@"^\s*(`{3,}|~{3,})(.*)$")] private static partial Regex FenceRegex();
    [GeneratedRegex(@"^\s{0,3}(#{1,6})\s+(.*)$")] private static partial Regex HeadingRegex();
    [GeneratedRegex(@"^(\*\s*){3,}$|^(-\s*){3,}$|^(_\s*){3,}$")] private static partial Regex RuleRegex();
    [GeneratedRegex(@"^\s*([-*+]|\d{1,9}[.)])\s+(.*)$")] private static partial Regex ListItemRegex();
    [GeneratedRegex(@"^\s*(\d{1,9})[.)]")] private static partial Regex OrderedStartRegex();
    [GeneratedRegex(@"\[([^\]]*)\]\(([^)\s]+)\)")] private static partial Regex LinkRegex();
}
