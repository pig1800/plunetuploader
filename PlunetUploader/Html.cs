using System.Net;
using System.Text;

namespace PlunetUploader;

/// <summary>Minimal, tolerant HTML DOM - just enough for Plunet's server-generated pages.</summary>
public abstract class HNode
{
    public HElement? Parent;
}

public sealed class HText(string text) : HNode
{
    public string Text = text;
}

public sealed class HElement(string tag) : HNode
{
    public string Tag = tag;
    public readonly Dictionary<string, string> Attrs = new(StringComparer.OrdinalIgnoreCase);
    public readonly List<HNode> Children = [];
    /// <summary>For &lt;form&gt;: controls associated with it (HTML5 "form owner"), in document order.</summary>
    public List<HElement>? FormControls;

    public string? Attr(string name) => Attrs.TryGetValue(name, out var v) ? v : null;
    public bool Has(string name) => Attrs.ContainsKey(name);
    public string Id => Attr("id") ?? "";

    public bool HasClass(string cls) =>
        (Attr("class") ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Contains(cls);

    public IEnumerable<HElement> ChildElements => Children.OfType<HElement>();

    public IEnumerable<HElement> Descendants()
    {
        var stack = new Stack<HElement>();
        for (int i = Children.Count - 1; i >= 0; i--)
            if (Children[i] is HElement e) stack.Push(e);
        while (stack.Count > 0)
        {
            var e = stack.Pop();
            yield return e;
            for (int i = e.Children.Count - 1; i >= 0; i--)
                if (e.Children[i] is HElement c) stack.Push(c);
        }
    }

    /// <summary>All nodes below this one in document order.</summary>
    public IEnumerable<HNode> DescendantNodes()
    {
        var stack = new Stack<HNode>();
        for (int i = Children.Count - 1; i >= 0; i--) stack.Push(Children[i]);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            yield return n;
            if (n is HElement e)
                for (int i = e.Children.Count - 1; i >= 0; i--) stack.Push(e.Children[i]);
        }
    }

    public IEnumerable<HElement> Elements(string tag) => Descendants().Where(e => e.Tag == tag);
    public HElement? ById(string id) => Descendants().FirstOrDefault(e => e.Attr("id") == id);

    public HElement? Closest(string tag)
    {
        for (var p = Parent; p != null; p = p.Parent)
            if (p.Tag == tag) return p;
        return null;
    }

    /// <summary>Visible text, whitespace-collapsed (like BeautifulSoup get_text(" ", strip=True)).</summary>
    public string Text(Func<HElement, bool>? skip = null)
    {
        var sb = new StringBuilder();
        Collect(this, sb, skip);
        return Html.Clean(sb.ToString());
    }

    static void Collect(HElement e, StringBuilder sb, Func<HElement, bool>? skip)
    {
        foreach (var c in e.Children)
        {
            if (c is HText t) sb.Append(t.Text).Append(' ');
            else if (c is HElement ce && ce.Tag != "script" && ce.Tag != "style" && (skip == null || !skip(ce)))
                Collect(ce, sb, skip);
        }
    }

    /// <summary>Raw text content (used for &lt;textarea&gt; values).</summary>
    public string RawText()
    {
        var sb = new StringBuilder();
        foreach (var n in DescendantNodes())
            if (n is HText t) sb.Append(t.Text);
        return sb.ToString();
    }

    public void SetRawText(string text)
    {
        Children.Clear();
        Children.Add(new HText(text) { Parent = this });
    }

    public void SetInnerHtml(string html)
    {
        Children.Clear();
        AppendHtml(html);
    }

    public void AppendHtml(string html)
    {
        var frag = Html.Parse(html);
        foreach (var n in frag.Children.ToList())
        {
            n.Parent = this;
            Children.Add(n);
        }
    }

    public void ReplaceWith(HElement other)
    {
        var p = Parent;
        if (p == null) return;
        int i = p.Children.IndexOf(this);
        if (i < 0) return;
        p.Children[i] = other;
        other.Parent = p;
    }
}

public static class Html
{
    static readonly HashSet<string> Void = ["area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta",
        "param", "source", "track", "wbr"];
    static readonly HashSet<string> RawText = ["script", "style", "textarea", "title"];
    static readonly HashSet<string> FormControlTags = ["input", "select", "textarea", "button"];

    public static string Clean(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length);
        bool space = false;
        foreach (var ch in s)
        {
            if (char.IsWhiteSpace(ch))   // includes NBSP
            {
                space = sb.Length > 0;
                continue;
            }
            if (space) sb.Append(' ');
            space = false;
            sb.Append(ch);
        }
        return sb.ToString();
    }

    public static HElement Parse(string s)
    {
        var root = new HElement("#root");
        var stack = new List<HElement> { root };
        HElement? form = null;
        int i = 0, n = s.Length;
        while (i < n)
        {
            int lt = s.IndexOf('<', i);
            if (lt < 0) { AddText(stack[^1], s[i..]); break; }
            if (lt > i) AddText(stack[^1], s[i..lt]);
            i = lt;
            if (string.CompareOrdinal(s, i, "<!--", 0, 4) == 0)
            {
                int e = s.IndexOf("-->", i + 4, StringComparison.Ordinal);
                i = e < 0 ? n : e + 3;
                continue;
            }
            if (i + 1 < n && (s[i + 1] == '!' || s[i + 1] == '?'))
            {
                int e = s.IndexOf('>', i);
                i = e < 0 ? n : e + 1;
                continue;
            }
            if (i + 1 < n && s[i + 1] == '/')
            {
                int j = i + 2;
                while (j < n && IsNameChar(s[j])) j++;
                string name = s[(i + 2)..j].ToLowerInvariant();
                int e = s.IndexOf('>', j);
                i = e < 0 ? n : e + 1;
                if (name == "form") form = null;
                if (name.Length > 0) Close(stack, name);
                continue;
            }
            if (i + 1 < n && char.IsAsciiLetter(s[i + 1]))
            {
                int j = i + 1;
                while (j < n && IsNameChar(s[j])) j++;
                var el = new HElement(s[(i + 1)..j].ToLowerInvariant());
                bool selfClose = false;
                while (j < n)
                {
                    while (j < n && char.IsWhiteSpace(s[j])) j++;
                    if (j >= n) break;
                    if (s[j] == '>') { j++; break; }
                    if (s[j] == '/')
                    {
                        if (j + 1 < n && s[j + 1] == '>') { selfClose = true; j += 2; break; }
                        j++;
                        continue;
                    }
                    int a = j;
                    while (j < n && !char.IsWhiteSpace(s[j]) && s[j] != '=' && s[j] != '>' &&
                           !(s[j] == '/' && j + 1 < n && s[j + 1] == '>')) j++;
                    string an = s[a..j].ToLowerInvariant();
                    while (j < n && char.IsWhiteSpace(s[j])) j++;
                    string av = "";
                    if (j < n && s[j] == '=')
                    {
                        j++;
                        while (j < n && char.IsWhiteSpace(s[j])) j++;
                        if (j < n && (s[j] == '"' || s[j] == '\''))
                        {
                            char q = s[j];
                            int e = s.IndexOf(q, j + 1);
                            if (e < 0) e = n;
                            av = s[(j + 1)..e];
                            j = Math.Min(n, e + 1);
                        }
                        else
                        {
                            int a2 = j;
                            while (j < n && !char.IsWhiteSpace(s[j]) && s[j] != '>') j++;
                            av = s[a2..j];
                        }
                        av = WebUtility.HtmlDecode(av);
                    }
                    if (an.Length > 0) el.Attrs.TryAdd(an, av);
                }
                i = j;
                ImplicitClose(stack, el.Tag);
                var parent = stack[^1];
                el.Parent = parent;
                parent.Children.Add(el);
                if (el.Tag == "form")
                {
                    form = el;
                    el.FormControls = [];
                }
                else if (form != null && FormControlTags.Contains(el.Tag))
                    form.FormControls!.Add(el);

                if (Void.Contains(el.Tag) || selfClose) continue;
                if (RawText.Contains(el.Tag))
                {
                    int e = s.IndexOf("</" + el.Tag, i, StringComparison.OrdinalIgnoreCase);
                    if (e < 0) e = n;
                    string raw = s[i..e];
                    if (raw.Length > 0)
                        el.Children.Add(new HText(el.Tag is "textarea" or "title" ? WebUtility.HtmlDecode(raw) : raw)
                            { Parent = el });
                    int gt = e < n ? s.IndexOf('>', e) : -1;
                    i = gt < 0 ? n : gt + 1;
                    continue;
                }
                stack.Add(el);
                continue;
            }
            AddText(stack[^1], "<");
            i++;
        }
        return root;
    }

    static bool IsNameChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ':' or '.';

    static void AddText(HElement parent, string raw)
    {
        if (raw.Length == 0) return;
        parent.Children.Add(new HText(WebUtility.HtmlDecode(raw)) { Parent = parent });
    }

    static void Close(List<HElement> stack, string name)
    {
        for (int k = stack.Count - 1; k >= 1; k--)
        {
            if (stack[k].Tag == name)
            {
                stack.RemoveRange(k, stack.Count - k);
                return;
            }
        }
    }

    static void PopTo(List<HElement> stack, string[] targets, string[] barriers)
    {
        for (int k = stack.Count - 1; k >= 1; k--)
        {
            var t = stack[k].Tag;
            if (barriers.Contains(t)) return;
            if (targets.Contains(t))
            {
                stack.RemoveRange(k, stack.Count - k);
                return;
            }
        }
    }

    static void ImplicitClose(List<HElement> stack, string tag)
    {
        switch (tag)
        {
            case "tr": PopTo(stack, ["tr"], ["table", "tbody", "thead", "tfoot"]); break;
            case "td" or "th": PopTo(stack, ["td", "th"], ["tr", "table"]); break;
            case "li": PopTo(stack, ["li"], ["ul", "ol"]); break;
            case "option": PopTo(stack, ["option"], ["select", "optgroup", "datalist"]); break;
            case "p": if (stack[^1].Tag == "p") stack.RemoveAt(stack.Count - 1); break;
        }
    }
}
