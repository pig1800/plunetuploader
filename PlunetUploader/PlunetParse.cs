using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PlunetUploader;

/// <summary>Parsing and request building for Plunet 10 (no network). Derived from a recorded browser session.</summary>
public static partial class PlunetParse
{
    public static readonly (string Key, string Title)[] CoreTabs =
        [("FDJob011", "All"), ("FDJob015", "In progress"), ("FDJob016", "Delivered"), ("FDJob017", "Approved")];
    public static readonly string[] DeliverableStatuses = ["in progress", "overdue"];
    public static readonly string[] UploadableStatuses = ["in progress", "overdue", "delivered"];
    public const string FinalDeliveryValue = "JobJobEndLieferung";
    public const string DeliveryMemoField = "+inp+JobLieferMemo";
    static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // ------------------------------------------------------------------ encoding
    /// <summary>Same as JavaScript encodeURIComponent.</summary>
    public static string EncodeUriComponent(string s) =>
        Uri.EscapeDataString(s).Replace("%21", "!").Replace("%2A", "*").Replace("%27", "'")
            .Replace("%28", "(").Replace("%29", ")");

    // ------------------------------------------------------------------ dates / sizes
    [GeneratedRegex(@"(\d{1,4})([./-])(\d{1,2})\2(\d{1,4})(?:\s*(\d{1,2}):(\d{2})(?::\d{2})?\s*(上午|下午|午前|午後|AM|PM|am|pm|a\.m\.|p\.m\.)?)?")]
    private static partial Regex DateRe();

    public static (DateTime? Value, bool HasTime) ParseDate(string? text)
    {
        var m = DateRe().Match(text ?? "");
        if (!m.Success) return (null, false);
        string a = m.Groups[1].Value, sep = m.Groups[2].Value;
        int ia = int.Parse(a), ib = int.Parse(m.Groups[3].Value), ic = int.Parse(m.Groups[4].Value);
        int y, mo, d;
        if (a.Length == 4) (y, mo, d) = (ia, ib, ic);
        else if (sep == "/" && ia <= 12) (mo, d, y) = (ia, ib, ic);
        else (d, mo, y) = (ia, ib, ic);
        if (y < 100) y += 2000;
        bool hasTime = m.Groups[5].Success;
        int h = hasTime ? int.Parse(m.Groups[5].Value) : 23, mi = hasTime ? int.Parse(m.Groups[6].Value) : 59;
        if (m.Groups[7].Success)
        {
            string ap = m.Groups[7].Value;
            bool pm = ap is "下午" or "午後" || ap.StartsWith('p') || ap.StartsWith('P');
            if (pm && h < 12) h += 12;
            else if (!pm && h == 12) h = 0;
        }
        try { return (new DateTime(y, mo, d, h, mi, 0), hasTime); }
        catch (ArgumentOutOfRangeException) { return (null, false); }
    }

    public static string NormalizeDate(string? text)
    {
        var (dt, hasTime) = ParseDate(text);
        if (dt is null) return Html.Clean(text);
        return dt.Value.ToString(hasTime ? "yyyy-MM-dd HH:mm" : "yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    public static bool IsJustADate(string text)
    {
        var m = DateRe().Match(text.Trim());
        return m.Success && m.Index == 0 && m.Length == text.Trim().Length;
    }

    [GeneratedRegex(@"([\d.,]+)\s*([kKmMgGtT]?)i?[bB]")]
    private static partial Regex SizeRe();

    public static long? ParseSize(string? text)
    {
        var m = SizeRe().Match(Html.Clean(text));
        if (!m.Success) return null;
        if (!double.TryParse(m.Groups[1].Value.Replace(",", ""), NumberStyles.Float, CultureInfo.InvariantCulture,
                out var num)) return null;
        double mult = m.Groups[2].Value.ToLowerInvariant() switch
        {
            "k" => 1024, "m" => 1024d * 1024, "g" => 1024d * 1024 * 1024, "t" => 1024d * 1024 * 1024 * 1024, _ => 1
        };
        return (long)(num * mult);
    }

    // ------------------------------------------------------------------ forms
    public static HElement? MainForm(HElement doc) =>
        doc.ById("form1") ?? doc.Elements("form").FirstOrDefault(f => f.Attr("name") == "form1") ??
        doc.Elements("form").FirstOrDefault();

    /// <summary>Serialise a form like a browser does on submit.</summary>
    public static List<KeyValuePair<string, string>> FormFields(HElement form)
    {
        var res = new List<KeyValuePair<string, string>>();
        var controls = form.FormControls is { Count: > 0 } fc ? fc
            : form.Descendants().Where(e => e.Tag is "input" or "select" or "textarea").ToList();
        foreach (var el in controls)
        {
            var name = el.Attr("name");
            if (string.IsNullOrEmpty(name) || el.Has("disabled")) continue;
            switch (el.Tag)
            {
                case "input":
                    var t = (el.Attr("type") ?? "text").ToLowerInvariant();
                    if (t is "submit" or "button" or "image" or "reset" or "file") continue;
                    if (t is "checkbox" or "radio")
                    {
                        if (el.Has("checked")) res.Add(new(name, el.Attr("value") ?? "on"));
                        continue;
                    }
                    res.Add(new(name, el.Attr("value") ?? ""));
                    break;
                case "select":
                    var opts = el.Elements("option").ToList();
                    var chosen = opts.Where(o => o.Has("selected")).ToList();
                    if (el.Has("multiple"))
                        res.AddRange(chosen.Select(o => new KeyValuePair<string, string>(name, o.Attr("value") ?? o.Text())));
                    else if ((chosen.FirstOrDefault() ?? opts.FirstOrDefault()) is { } o)
                        res.Add(new(name, o.Attr("value") ?? o.Text()));
                    break;
                case "textarea":
                    res.Add(new(name, el.RawText()));
                    break;
            }
        }
        return res;
    }

    public static void SetField(List<KeyValuePair<string, string>> fields, string name, string value)
    {
        int i = fields.FindIndex(f => f.Key == name);
        if (i >= 0) fields[i] = new(name, value);
        else fields.Add(new(name, value));
    }

    // ------------------------------------------------------------------ job list
    public sealed record Category(string Key, string Title, int? Count, bool Sub, string ParentTitle);

    [GeneratedRegex(@"JS_DoEdit_SetAnker\('(FDJob\d+)'\)")]
    private static partial Regex CategoryRe();

    [GeneratedRegex(@"^(.*?)\s*\((\d+)\)$")]
    private static partial Regex CountRe();

    public static List<Category> ParseCategories(HElement doc)
    {
        var res = new List<Category>();
        string parent = "";
        foreach (var a in doc.Elements("a"))
        {
            var m = CategoryRe().Match(a.Attr("onclick") ?? "");
            if (!m.Success) continue;
            var text = a.Text();
            var cm = CountRe().Match(text);
            string title = cm.Success ? cm.Groups[1].Value : text;
            int? count = cm.Success ? int.Parse(cm.Groups[2].Value) : null;
            bool sub = a.HasClass("subContent");
            if (!sub) parent = title;
            res.Add(new Category(m.Groups[1].Value, title, count, sub, sub ? parent : ""));
        }
        return res;
    }

    /// <summary>The four core tabs always; any other job category only while it has jobs.</summary>
    public static List<JobTab> ChooseTabs(List<Category> cats)
    {
        var res = new List<JobTab>();
        var seen = new HashSet<string>();
        foreach (var c in cats)
        {
            if (!seen.Add(c.Key)) continue;
            bool core = CoreTabs.Any(t => t.Key == c.Key);
            if (!core && (c.Count ?? 0) <= 0) continue;
            var title = c.Sub && c.ParentTitle != "" ? $"{c.ParentTitle} › {c.Title}" : c.Title;
            res.Add(new JobTab(c.Key, title == "" ? c.Key : title, c.Count));
        }
        for (int k = 0; k < CoreTabs.Length; k++)
            if (!res.Any(t => t.Key == CoreTabs[k].Key))
                res.Insert(Math.Min(res.Count, k), new JobTab(CoreTabs[k].Key, CoreTabs[k].Title, null));
        return res;
    }

    [GeneratedRegex(@"Results:\s*(\d+)")]
    private static partial Regex ResultsRe();

    public static int? ResultsCount(HElement doc)
    {
        var m = ResultsRe().Match(doc.Text());
        return m.Success ? int.Parse(m.Groups[1].Value) : null;
    }

    [GeneratedRegex(@"SelectTabelle\('(OutTab1OTP5\d+)'\)")]
    private static partial Regex PageButtonRe();

    public static Dictionary<int, string> PageButtons(HElement doc)
    {
        var res = new Dictionary<int, string>();
        foreach (var b in doc.Descendants())
        {
            var m = PageButtonRe().Match(b.Attr("onclick") ?? "");
            if (m.Success && int.TryParse(b.Text(), out int page)) res.TryAdd(page, m.Groups[1].Value);
        }
        return res;
    }

    static List<string> HeaderMap(HElement table)
    {
        foreach (var tr in table.Descendants().Where(e => e.Tag == "tr"))
        {
            var texts = tr.ChildElements.Where(c => c.Tag is "th" or "td").Select(c => c.Text()).ToList();
            if (texts.Any(t => t.StartsWith("Job no", StringComparison.OrdinalIgnoreCase))) return texts;
        }
        return [];
    }

    [GeneratedRegex(@"^job_modal__(\d+)_(\d+)$")]
    private static partial Regex ModalIdRe();

    public static List<Job> ParseJobRows(HElement doc)
    {
        var res = new List<Job>();
        var headers = new Dictionary<HElement, List<string>>();
        foreach (var a in doc.Elements("a"))
        {
            var modalId = a.Attr("modal-id");
            if (modalId == null || !modalId.StartsWith("job_modal__")) continue;
            var tr = a.Closest("tr");
            if (tr == null) continue;
            var table = tr.Closest("table");
            List<string> hdr = [];
            if (table != null && !headers.TryGetValue(table, out hdr!)) headers[table] = hdr = HeaderMap(table);
            var cells = tr.ChildElements.Where(c => c.Tag == "td").ToList();
            var vals = new Dictionary<string, string>();
            for (int k = 0; k < cells.Count; k++)
                vals[k < hdr.Count ? hdr[k] : $"col{k}"] = cells[k].Text();
            string V(string key) => vals.TryGetValue(key, out var v) ? v : "";

            var raw = a.Attr("modal-params") ?? "";
            string key = "", art = "";
            try
            {
                using var js = JsonDocument.Parse(Uri.UnescapeDataString(raw));
                if (js.RootElement.TryGetProperty("job-id", out var jid)) key = jid.ToString();
                if (js.RootElement.TryGetProperty("projekt-art", out var pa)) art = pa.ToString();
            }
            catch (JsonException) { }
            var mm = ModalIdRe().Match(modalId);
            if (key == "" && mm.Success) key = mm.Groups[2].Value;
            if (art == "" && mm.Success) art = mm.Groups[1].Value;

            var (due, hasTime) = ParseDate(V("Due date"));
            res.Add(new Job
            {
                Id = a.Text() is { Length: > 0 } t ? t : V("Job no."),
                Key = key, ProjektArt = art == "" ? "3" : art, ModalId = modalId, ModalParams = raw,
                Name = V("Description"), Contact = V("Contact person for job"), Start = V("Start date"),
                DueText = V("Due date"), Due = due, DueHasTime = hasTime, NetQuantity = V("Net quantity"),
                WorkVolume = V("Work volume"), FinalPrice = V("Final price"), Status = V("Status"),
            });
        }
        return res;
    }

    // ------------------------------------------------------------------ job popup (modal)
    public static string ModalUrl(string modalId, string rawParams) =>
        $"/rs/modal/{modalId}?modal-params={Uri.EscapeDataString(rawParams)}";

    public static string DefaultModalParams(string jobKey, string art) =>
        Uri.EscapeDataString($"{{\"job-id\":{jobKey},\"tab\":0,\"projekt-art\":{art}}}");

    [GeneratedRegex(@"callAjx\((.*)\)\s*;?", RegexOptions.Singleline)]
    private static partial Regex CallAjxRe();

    /// <summary>'callAjx("a", "b", "c", {}, ["d"]);' -> the 5 arguments.</summary>
    public static JsonElement[]? ParseCallAjx(string? onclick)
    {
        var m = CallAjxRe().Match(onclick ?? "");
        if (!m.Success) return null;
        var inner = m.Groups[1].Value.Trim();
        foreach (var candidate in new[] { inner, inner.Replace('\'', '"') })
        {
            try
            {
                using var doc = JsonDocument.Parse($"[{candidate}]");
                var arr = doc.RootElement.EnumerateArray().Select(e => e.Clone()).ToArray();
                if (arr.Length == 5) return arr;
            }
            catch (JsonException) { }
        }
        return null;
    }

    public static HElement ModalRoot(HElement doc, string modalId) => doc.ById(modalId) ?? doc;

    public sealed class ModalInfo
    {
        public List<KeyValuePair<string, string>> Pairs = [];
        public string Status = "", Email = "";
        public Dictionary<string, string> Folders = new();
        public Dictionary<string, int> FolderCounts = new();
        public List<string> Instructions = [];
        public List<KeyValuePair<string, string>> Languages = [];
        public string Get(string label) => Pairs.FirstOrDefault(p => p.Key == label).Value ?? "";
    }

    [GeneratedRegex(@"mailto:([^?'""&\s]+)")]
    private static partial Regex MailRe();

    [GeneratedRegex(@"DoDoku\('[^']*'\s*,\s*'([^']+)'\)")]
    private static partial Regex DoDokuRe();

    static bool IsValueJunk(HElement e) =>
        e.Tag is "label" or "ul" || e.HasClass("btn-group") || e.HasClass("dropdown-menu") || e.HasClass("hiddenLabel");

    public static ModalInfo ParseModal(HElement doc, string modalId)
    {
        var root = ModalRoot(doc, modalId);
        var info = new ModalInfo();
        foreach (var row in root.Descendants().Where(e => e.Tag == "div" && e.HasClass("form-row")))
        {
            var cells = row.ChildElements.Where(c => c.Tag == "div" && c.HasClass("form-cell")).ToList();
            if (cells.Count < 2) continue;
            var lab = cells[0].Elements("label").FirstOrDefault();
            var label = (lab ?? cells[0]).Text().TrimEnd('*').Trim();
            if (label != "") info.Pairs.Add(new(label, cells[1].Text(IsValueJunk)));
        }
        var badge = root.Descendants().FirstOrDefault(e => e.Id.EndsWith("StatusBadge", StringComparison.Ordinal));
        info.Status = badge?.Text() ?? "";
        foreach (var e in root.Descendants())
        {
            foreach (var v in e.Attrs.Values)
            {
                if (info.Email == "" && MailRe().Match(v) is { Success: true } mm) info.Email = mm.Groups[1].Value;
            }
            if (e.Tag != "a") continue;
            var dm = DoDokuRe().Match(e.Attr("onclick") ?? "");
            if (!dm.Success) continue;
            var path = Uri.UnescapeDataString(dm.Groups[1].Value);
            var low = path.TrimEnd('/').ToLowerInvariant();
            var kind = low.EndsWith("!_in") ? "in" : low.EndsWith("!_out") ? "out" : "other";
            info.Folders.TryAdd(kind, path);
            if (int.TryParse(e.Text(), out int count)) info.FolderCounts.TryAdd(kind, count);
        }
        var il = root.ById("instructionlist");
        if (il != null)
            foreach (var tr in il.Elements("tbody").SelectMany(b => b.Elements("tr")))
                if (tr.Text() is { Length: > 0 } t) info.Instructions.Add(t);
        var wi = root.ById("workinstructions");
        if (wi != null)
            foreach (var ul in wi.Elements("ul").Where(u => u.HasClass("status-list")))
                foreach (var li in ul.Elements("li"))
                    if (li.Text() is { Length: > 0 } t) info.Instructions.Add(t);
        // languages: label followed by its value text
        var nodes = root.DescendantNodes().ToList();
        for (int k = 0; k < nodes.Count; k++)
        {
            if (nodes[k] is not HElement { Tag: "label" } le) continue;
            var lt = le.Text();
            if (lt is not ("Source language" or "Target language")) continue;
            for (int q = k + 1; q < nodes.Count; q++)
                if (nodes[q] is HText tx && Html.Clean(tx.Text) is { Length: > 0 } val && val != lt)
                {
                    info.Languages.Add(new(lt, val));
                    break;
                }
        }
        return info;
    }

    /// <summary>Text of the popup's "Work instructions" section: checklist items, status items and the
    /// comment block(s) (label "Comment", text with its line breaks kept). Empty if there is none.</summary>
    public static string WorkInstructions(HElement doc, string modalId)
    {
        var wi = ModalRoot(doc, modalId).ById("workinstructions");
        if (wi == null) return "";
        var parts = new List<string>();
        var items = new List<string>();
        foreach (var tr in wi.Descendants().Where(e => e.Tag == "tr" && e.Closest("tbody") != null))
            if (tr.Text() is { Length: > 0 } t) items.Add("- " + t);
        foreach (var li in wi.Descendants().Where(e => e.Tag == "li" && e.Closest("ul")?.HasClass("status-list") == true))
            if (li.Text() is { Length: > 0 } t) items.Add("- " + t);
        if (items.Count > 0) parts.Add(string.Join("\n", items));
        foreach (var box in wi.Descendants().Where(e => e.HasClass("textarea-print")))
        {
            var text = Regex.Replace(box.RawText().Replace("\r\n", "\n").Replace('\r', '\n'), @"[ \t]+\n", "\n");
            text = Regex.Replace(text, @"\n{3,}", "\n\n").Trim();
            if (text == "") continue;
            var label = box.Parent?.ChildElements.FirstOrDefault(e => e.Tag == "label")?.Text() ?? "";
            parts.Add(label != "" && label != "Comment" ? label + ":\n" + text : text);
        }
        return string.Join("\n\n", parts);
    }

    public static JsonElement[]? FindFinalDeliveryArgs(HElement doc, string modalId) =>
        ModalRoot(doc, modalId).Descendants()
            .Where(e => (e.Attr("onclick") ?? "").Contains(FinalDeliveryValue))
            .Select(e => ParseCallAjx(e.Attr("onclick"))).FirstOrDefault(a => a != null);

    public static JsonElement[]? FindTabArgs(HElement doc, string modalId, string tabDomId = "modalTab-lieferung")
    {
        var a = ModalRoot(doc, modalId).ById(tabDomId);
        return a == null ? null : ParseCallAjx(a.Attr("onclick"));
    }

    public static JsonElement[] CloseArgs(HElement doc, string modalId)
    {
        var el = doc.Descendants().FirstOrDefault(e => e.Has("on-modal-close"));
        if (el != null)
        {
            try
            {
                using var js = JsonDocument.Parse(el.Attr("on-modal-close")!);
                var arr = js.RootElement.EnumerateArray().Select(e => e.Clone()).ToArray();
                if (arr.Length == 5) return arr;
            }
            catch (JsonException) { }
        }
        using var d = JsonDocument.Parse($"[\"modal-close{modalId}\", \"\", \"\", {{}}, [\"{modalId}\"]]");
        return d.RootElement.EnumerateArray().Select(e => e.Clone()).ToArray();
    }

    // ------------------------------------------------------------------ /ajaxGWT
    /// <summary>Mimics extractParameters() of Plunet's app.js. Values are string or List&lt;string&gt;.</summary>
    public static List<KeyValuePair<string, object>> CollectInputs(HElement doc, string containerId)
    {
        var container = (containerId != "" ? doc.ById(containerId) : null) ?? doc;
        var res = new List<KeyValuePair<string, object>>();
        void Put(string k, object v)
        {
            int i = res.FindIndex(p => p.Key == k);
            if (i >= 0) res[i] = new(k, v);
            else res.Add(new(k, v));
        }
        foreach (var el in container.Descendants().Where(e => e.Tag is "input" or "textarea" or "select"))
        {
            var name = el.Attr("name");
            if (string.IsNullOrEmpty(name)) continue;
            var t = (el.Attr("type") ?? "").ToLowerInvariant();
            if (t is "checkbox" or "radio" && !el.Has("checked")) continue;
            if (el.Tag == "textarea") Put(name, el.RawText());
            else if (el.Tag == "select")
            {
                var opts = el.Elements("option").ToList();
                var chosen = opts.Where(o => o.Has("selected")).Select(o => o.Attr("value") ?? o.Text()).ToList();
                if (el.Has("multiple")) Put(name, chosen);
                else Put(name, chosen.FirstOrDefault() ?? opts.FirstOrDefault()?.Attr("value") ?? "");
            }
            else Put(name, el.Attr("value") ?? "");
        }
        foreach (var el in container.Descendants().Where(e => e.Has("data-bound")))
        {
            var name = el.Attr("data-bound")!;
            var target = name != "" ? doc.ById(name) : null;
            if (target != null) Put(name, target.Attr("value") ?? target.Text());
        }
        return res;
    }

    public static string BuildAjaxBody(string type, string selectedValue, JsonElement? parameters,
        IEnumerable<string> relatives, List<KeyValuePair<string, object>> inputs)
    {
        var data = new List<KeyValuePair<string, object>> { new("CheckXYZ", "Send"), new("selectedValue", selectedValue) };
        void Put(string k, object v)
        {
            int i = data.FindIndex(p => p.Key == k);
            if (i >= 0) data[i] = new(k, v);
            else data.Add(new(k, v));
        }
        if (parameters is { ValueKind: JsonValueKind.Object } po)
            foreach (var p in po.EnumerateObject()) Put(p.Name, p.Value.Clone());
        foreach (var kv in inputs) Put(kv.Key, kv.Value);

        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WriteStartArray("relatives");
            foreach (var r in relatives) w.WriteStringValue(r);
            w.WriteEndArray();
            w.WriteString("type", type);
            w.WriteStartObject("data");
            foreach (var (k, v) in data)
            {
                w.WritePropertyName(k);
                switch (v)
                {
                    case string s: w.WriteStringValue(s); break;
                    case List<string> list:
                        w.WriteStartArray();
                        foreach (var s in list) w.WriteStringValue(s);
                        w.WriteEndArray();
                        break;
                    case JsonElement je: je.WriteTo(w); break;
                    default: w.WriteStringValue(v?.ToString() ?? ""); break;
                }
            }
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return EncodeUriComponent(Encoding.UTF8.GetString(ms.ToArray()));
    }

    public sealed record AjaxAction(int Action, string TargetId, string Value);

    public static List<AjaxAction> ParseAjaxResponse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var res = new List<AjaxAction>();
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return res;
        foreach (var a in doc.RootElement.EnumerateArray())
        {
            if (a.ValueKind != JsonValueKind.Object) continue;
            int act = a.TryGetProperty("action", out var ap) && ap.TryGetInt32(out var ai) ? ai : 0;
            string tid = a.TryGetProperty("targetID", out var tp) ? tp.ToString() : "";
            string val = a.TryGetProperty("actionValue", out var vp) ? vp.ToString() : "";
            res.Add(new AjaxAction(act, tid, val));
        }
        return res;
    }

    /// <summary>Apply the DOM-update actions of an /ajaxGWT response to our copy of the popup.</summary>
    public static void ApplyActions(HElement doc, List<AjaxAction> actions)
    {
        foreach (var a in actions)
        {
            if (a.Action is not (1 or 3 or 6) || a.TargetId == "") continue;
            var target = doc.ById(a.TargetId);
            if (target == null) continue;
            switch (a.Action)
            {
                case 1: target.SetInnerHtml(a.Value); break;
                case 3: target.AppendHtml(a.Value); break;
                case 6:
                    var replacement = Html.Parse(a.Value).ById(a.TargetId);
                    if (replacement != null) target.ReplaceWith(replacement);
                    break;
            }
        }
    }

    [GeneratedRegex(@"""messages""\s*:\s*(\[.*?\])\s*\}", RegexOptions.Singleline)]
    private static partial Regex MessagesRe();

    public static List<JsonElement> AjaxMessages(List<AjaxAction> actions)
    {
        var res = new List<JsonElement>();
        foreach (var a in actions.Where(a => a.Action == 7))
        {
            var m = MessagesRe().Match(a.Value);
            if (!m.Success) continue;
            try
            {
                using var d = JsonDocument.Parse(m.Groups[1].Value);
                res.AddRange(d.RootElement.EnumerateArray().Select(e => e.Clone()));
            }
            catch (JsonException)
            {
                using var d = JsonDocument.Parse(JsonSerializer.Serialize(m.Groups[1].Value));
                res.Add(d.RootElement.Clone());
            }
        }
        return res;
    }

    [GeneratedRegex(@"error|fehler|failed|not possible|nicht möglich", RegexOptions.IgnoreCase)]
    private static partial Regex ErrorWordsRe();

    public static bool MessageIsError(JsonElement msg)
    {
        if (msg.ValueKind == JsonValueKind.Object)
        {
            foreach (var k in new[] { "type", "severity", "level", "messageType", "kind" })
                if (msg.TryGetProperty(k, out var v) &&
                    Regex.IsMatch(v.ToString(), "error|fehler|fail|danger", RegexOptions.IgnoreCase))
                    return true;
            return false;
        }
        return ErrorWordsRe().IsMatch(msg.ToString());
    }

    public static string MessageText(JsonElement msg)
    {
        if (msg.ValueKind == JsonValueKind.Object)
        {
            foreach (var k in new[] { "text", "message", "msg", "value", "content" })
                if (msg.TryGetProperty(k, out var v) && v.ToString() is { Length: > 0 } s)
                    return Html.Parse(s).Text();
            return msg.GetRawText();
        }
        return Html.Clean(msg.ToString());
    }

    // ------------------------------------------------------------------ file manager
    public static string FilesUrl(string folder) =>
        $"/pagesUTF8/Sys_DirAnzeige.jsp?AnzeigeText=&Pfad={Uri.EscapeDataString(folder).Replace("%21", "!")}&UPfade=true";

    public static List<JobFile> ParseFiles(HElement doc)
    {
        var res = new List<JobFile>();
        foreach (var row in doc.Descendants().Where(e => e.Tag == "div" && e.HasClass("filebrowser-row")))
        {
            var cb = row.Elements("input").FirstOrDefault(i => (i.Attr("name") ?? "").StartsWith("ChkFDirAnzeige"));
            if (cb == null) continue;
            var link = row.Elements("a").FirstOrDefault(a => a.Has("download"));
            if (link == null) continue;   // folder
            var name = link.Attr("download") is { Length: > 0 } dn ? dn : cb.Attr("name")!["ChkFDirAnzeige".Length..];
            var date = row.Descendants().FirstOrDefault(e => e.HasClass("filebrowser-date"));
            var size = row.Descendants().FirstOrDefault(e => e.HasClass("filebrowser-size"));
            res.Add(new JobFile
            {
                Name = name, Size = ParseSize(size?.Text()), Date = NormalizeDate(date?.Text()),
                Href = link.Attr("href") ?? "", CheckboxName = cb.Attr("name")!, CheckboxValue = cb.Attr("value") ?? "",
            });
        }
        return res;
    }

    // ------------------------------------------------------------------ upload
    /// <summary>Returns (query string for /NewUpload, X-Destination header value).</summary>
    public static (string Query, string Destination) UploadTarget(string folder)
    {
        var inner = EncodeUriComponent(folder.Replace('/', '\\'));
        var consumer = "{\"uploadto\":" + JsonSerializer.Serialize(inner, Relaxed) + "}";
        return ($"consumer-name=FileSystem&consumer-params={Uri.EscapeDataString(consumer)}", consumer);
    }

    [GeneratedRegex(@"^(.+)-([A-Za-z]+)-(\d+)$")]
    private static partial Regex JobNoRe();

    /// <summary>Fallback: O-2026-28437-LMT-004 -> /order/O-2026-28437/_LMT/004/!_In</summary>
    public static string? DeriveFolder(string jobNo, string kind = "In")
    {
        var m = JobNoRe().Match(jobNo);
        return m.Success ? $"/order/{m.Groups[1].Value}/_{m.Groups[2].Value}/{m.Groups[3].Value}/!_{kind}" : null;
    }
}
