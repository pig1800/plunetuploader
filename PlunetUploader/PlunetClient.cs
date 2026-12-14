using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PlunetUploader;

/// <summary>
/// Talks to Plunet like the browser does. Not thread-safe: call it from one queue only.
/// Data model: ONE request for the "All" job list gives every job with its status; tabs and
/// details are built locally from that. The job popup is only opened for the final delivery.
/// </summary>
public sealed class PlunetClient : IDisposable
{
    const string ListPage = "/pagesUTF8/buero_termine.jsp";
    const string FilesPage = "/pagesUTF8/Sys_DirAnzeige.jsp";
    const string AllJobsCategory = "FDJob011";
    const string UA = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) " +
                      "Chrome/131.0.0.0 Safari/537.36 Edg/131.0.0.0";
    static readonly TimeSpan SessionCheckAfter = TimeSpan.FromMinutes(2);
    static readonly TimeSpan RequestTimeout = TimeSpan.FromMinutes(3);

    HttpClient? http;
    string user = "", password = "";
    List<KeyValuePair<string, string>> listForm = [];
    DateTime lastOk = DateTime.MinValue;

    public string BaseUrl { get; private set; } = "";
    public string Csrf { get; private set; } = "";
    public string Who { get; private set; } = "";

    // ================================================================== HTTP helpers
    string Url(string path) => path.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? path : BaseUrl + path;

    async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, string what, TimeSpan? timeout = null)
    {
        if (http == null) throw new NotLoggedInException("Not connected");
        var method = req.Method;
        var path = req.RequestUri!.AbsolutePath;
        var shown = req.RequestUri.PathAndQuery;
        shown = shown[..Math.Min(140, shown.Length)];
        using var cts = new CancellationTokenSource(timeout ?? RequestTimeout);
        var sw = Stopwatch.StartNew();
        HttpResponseMessage r;
        try
        {
            r = await http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
        }
        catch (TaskCanceledException e) { throw new PlunetException($"{what}: Plunet did not answer in time", e); }
        catch (HttpRequestException e) { throw new PlunetException($"{what}: {e.Message}", e); }
        var finalPath = r.RequestMessage?.RequestUri?.AbsolutePath ?? path;
        Log.Info($"{method} {shown} -> {(int)r.StatusCode} ({sw.ElapsedMilliseconds} ms)" +
                 (finalPath != path ? $"  REDIRECTED to {finalPath}" : ""));
        // Plunet answers requests of an ended session with a redirect to the web app shell (/ui/)
        if (finalPath != path && finalPath.StartsWith("/ui", StringComparison.OrdinalIgnoreCase))
        {
            lastOk = DateTime.MinValue;
            throw new NotLoggedInException("Plunet ended the session (redirected to the login page)");
        }
        if (r.StatusCode == HttpStatusCode.Unauthorized)
        {
            lastOk = DateTime.MinValue;
            throw new NotLoggedInException("Plunet session expired");
        }
        if ((int)r.StatusCode >= 400) throw new PlunetException($"{what}: HTTP {(int)r.StatusCode}");
        if (r.Content.Headers.ContentType?.MediaType == "text/html")
        {
            // NB: normal pages contain "/ui/#/login" (logout link) - only look for a real login form
            var head = await r.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (Regex.IsMatch(head.Length > 20000 ? head[..20000] : head, "name=\"LoginName\"|id=\"loginForm\""))
            {
                lastOk = DateTime.MinValue;
                throw new NotLoggedInException("Plunet returned the login page - session expired");
            }
        }
        lastOk = DateTime.UtcNow;
        return r;
    }

    static HttpRequestMessage Req(HttpMethod m, string url, string accept, string? referer)
    {
        var req = new HttpRequestMessage(m, url);
        req.Headers.TryAddWithoutValidation("Accept", accept);
        if (referer != null) req.Headers.TryAddWithoutValidation("Referer", referer);
        return req;
    }

    const string AcceptJson = "application/json, text/plain, */*";
    const string AcceptHtml = "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8";

    async Task<string> GetStringAsync(string path, string what, string accept = AcceptHtml, string? referer = null)
    {
        using var r = await SendAsync(Req(HttpMethod.Get, Url(path), accept, Url(referer ?? "/ui/")), what);
        return await r.Content.ReadAsStringAsync();
    }

    async Task<string> PostFormAsync(string path, string what, List<KeyValuePair<string, string>> fields)
    {
        var req = Req(HttpMethod.Post, Url(path), AcceptHtml, Url(path));
        req.Headers.TryAddWithoutValidation("Origin", BaseUrl);
        req.Content = new FormUrlEncodedContent(fields);
        using var r = await SendAsync(req, what);
        return await r.Content.ReadAsStringAsync();
    }

    static void Dump(string name, string content)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DebugDir);
            File.WriteAllText(Path.Combine(AppPaths.DebugDir, $"{DateTime.Now:yyyyMMdd_HHmmss}_{name}"), content);
        }
        catch (Exception e) { Log.Error("debug dump failed", e); }
    }

    /// <summary>Run an operation; if Plunet ended the session, log in again once and repeat it.</summary>
    async Task<T> WithSession<T>(Func<Task<T>> op)
    {
        await EnsureAsync();
        try { return await op(); }
        catch (NotLoggedInException e)
        {
            Log.Info($"{e.Message} - logging in again and retrying");
            await LoginAsync();
            return await op();
        }
    }

    // ================================================================== session
    public async Task<string> ConnectAsync(string url, string userName, string pass)
    {
        url = url.Trim().TrimEnd('/');
        if (!Regex.IsMatch(url, "^https?://", RegexOptions.IgnoreCase)) url = "https://" + url;
        BaseUrl = Regex.Replace(url, @"(/ui)?/?(#.*)?$", "");
        user = userName;
        password = pass;
        await LoginAsync();
        return Who;
    }

    async Task LoginAsync()
    {
        http?.Dispose();
        var handler = new HttpClientHandler
        {
            CookieContainer = new CookieContainer(), UseCookies = true, AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.All,
        };
        http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UA);
        http.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");

        string pem;
        try
        {
            using (var r0 = await http.GetAsync(Url("/ui/"))) Log.Info($"GET /ui/ -> {(int)r0.StatusCode}");   // session cookie
            var enc = await GetStringAsync("/rs2/system/password/encryption", "Reading login key", AcceptJson);
            using var js = JsonDocument.Parse(enc);
            pem = js.RootElement.GetProperty("data").GetProperty("pem").GetProperty("value").GetString()!;
        }
        catch (JsonException e) { throw new PlunetException($"{BaseUrl} does not look like a Plunet server", e); }
        catch (KeyNotFoundException e) { throw new PlunetException($"{BaseUrl} does not look like a Plunet server", e); }
        catch (HttpRequestException e) { throw new PlunetException($"Cannot reach {BaseUrl}: {e.Message}", e); }

        using var rsa = RSA.Create();
        rsa.ImportFromPem(pem);
        var encrypted = Convert.ToBase64String(rsa.Encrypt(Encoding.UTF8.GetBytes(password), RSAEncryptionPadding.Pkcs1));

        var req = Req(HttpMethod.Post, Url("/login"), AcceptJson, Url("/ui/"));
        req.Headers.TryAddWithoutValidation("Origin", BaseUrl);
        req.Content = new FormUrlEncodedContent([new("LoginName", user), new("LoginPassword", encrypted)]);
        using (var cts = new CancellationTokenSource(RequestTimeout))
        using (var r = await http.SendAsync(req, cts.Token))
        {
            var body = await r.Content.ReadAsStringAsync();
            Log.Info($"POST /login -> {(int)r.StatusCode}");
            if (r.StatusCode != HttpStatusCode.OK || !body.Contains("entryPath"))
            {
                string msg = "";
                try
                {
                    using var j = JsonDocument.Parse(body);
                    foreach (var k in new[] { "message", "error", "errorMessage" })
                        if (j.RootElement.ValueKind == JsonValueKind.Object && j.RootElement.TryGetProperty(k, out var v))
                        {
                            msg = v.ToString();
                            break;
                        }
                }
                catch (JsonException) { }
                throw new PlunetException(
                    $"Login failed ({(int)r.StatusCode}): {(msg != "" ? msg : "wrong user name or password?")}");
            }
        }
        using (var me = JsonDocument.Parse(await GetStringAsync("/rs2/me", "Reading user", AcceptJson)))
        {
            var data = me.RootElement.GetProperty("data");
            Csrf = data.TryGetProperty("csrfToken", out var c) ? c.GetString() ?? "" : "";
            Who = data.TryGetProperty("loginName", out var w) ? w.GetString() ?? user : user;
        }
        // the job list form (needed to ask for the list)
        var dash = Html.Parse(await GetStringAsync(ListPage, "Opening job list"));
        if (PlunetParse.MainForm(dash) is { } form) listForm = PlunetParse.FormFields(form);
    }

    /// <summary>Verify the session after inactivity; silently log in again if it expired.</summary>
    public async Task EnsureAsync()
    {
        if (http == null) throw new NotLoggedInException("Not connected");
        if (DateTime.UtcNow - lastOk < SessionCheckAfter) return;
        var req = Req(HttpMethod.Get, Url("/rs2/me"), AcceptJson, Url("/ui/"));
        using var cts = new CancellationTokenSource(RequestTimeout);
        using var r = await http.SendAsync(req, cts.Token);
        if (r.StatusCode == HttpStatusCode.OK)
        {
            lastOk = DateTime.UtcNow;
            return;
        }
        Log.Info($"session expired ({(int)r.StatusCode}) - logging in again");
        await LoginAsync();
    }

    public void ForceSessionCheck() => lastOk = DateTime.MinValue;

    public async Task LogoutAsync()
    {
        if (http == null) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var _ = await http.GetAsync(Url("/logout"), cts.Token);
        }
        catch (Exception) { /* closing anyway */ }
    }

    public void Dispose() => http?.Dispose();

    // ================================================================== jobs (one list, everything else local)
    async Task<HElement> PostListAsync(string selectTab, string exitValue, string page = "1")
    {
        var fields = listForm.ToList();
        foreach (var (k, v) in new (string, string)[]
                 {
                     ("CSRF_NONCE", Csrf), ("exit", exitValue), ("SelectTab", selectTab), ("SaveButton", ""),
                     ("CheckXYZ", "Send"), ("OutTab1OTP4", "250"), ("+inp+OutTab1OTP3", page),
                     ("anchor", exitValue == "doedit" ? "AnchDash" : ""), ("HiddenWindowWidth", "1920"),
                     ("HiddenContentWidth", "1620"),
                 })
            PlunetParse.SetField(fields, k, v);
        var doc = Html.Parse(await PostFormAsync(ListPage, "Loading job list", fields));
        if (PlunetParse.MainForm(doc) is { } form) listForm = PlunetParse.FormFields(form);
        return doc;
    }

    /// <summary>All jobs with their status (one list request + paging). Tabs are built from the status locally.</summary>
    public Task<List<Job>> ListAllJobsAsync() => WithSession(async () =>
    {
        var doc = await PostListAsync(AllJobsCategory, "doedit");
        if (PlunetParse.MainForm(doc) == null)
        {
            Dump("joblist_unexpected.html", "(job list page had no form)");
            throw new PlunetException("Plunet did not return the job list");
        }
        var rows = PlunetParse.ParseJobRows(doc);
        int total = PlunetParse.ResultsCount(doc) ?? rows.Count, page = 1;
        while (total > rows.Count && page < 40)
        {
            if (!PlunetParse.PageButtons(doc).TryGetValue(page + 1, out var next))
            {
                Log.Info($"list has {total} results but only {rows.Count} rows and no page {page + 1} button");
                break;
            }
            doc = await PostListAsync(next, "", (page + 1).ToString());
            var known = rows.Select(r => r.Key).ToHashSet();
            var more = PlunetParse.ParseJobRows(doc).Where(r => !known.Contains(r.Key)).ToList();
            if (more.Count == 0) break;
            rows.AddRange(more);
            page++;
        }
        Log.Info($"job list: {rows.Count} jobs ({string.Join(", ", rows.GroupBy(r => r.Status).Select(g => $"{g.Key} {g.Count()}"))})");
        return rows;
    });

    public static string? UploadFolder(Job job) => PlunetParse.DeriveFolder(job.Id, "In");

    /// <summary>Everything we know from the job list row - no network.</summary>
    public static JobDetails BasicDetails(Job job)
    {
        var misc = new List<KeyValuePair<string, string>> { new("Job no.", job.Id), new("Internal id", job.Key) };
        if (job.WorkVolume != "") misc.Add(new("Work volume", job.WorkVolume.TrimEnd(',', ' ')));
        if (job.DueText != "") misc.Add(new("Due date (as shown in Plunet)", job.DueText));
        misc.Add(new("Upload folder", UploadFolder(job) ?? "?"));
        var low = job.Status.ToLowerInvariant();
        return new JobDetails
        {
            Job = job, Description = job.Name, ContactPerson = job.Contact,
            StartDate = PlunetParse.NormalizeDate(job.Start), DueDate = PlunetParse.NormalizeDate(job.DueText),
            NetQuantity = job.NetQuantity, FinalPrice = job.FinalPrice, Status = job.Status, Misc = misc,
            CanUpload = PlunetParse.UploadableStatuses.Any(low.Contains),
            CanDeliver = PlunetParse.DeliverableStatuses.Any(low.Contains),
        };
    }

    /// <summary>Files in the job's !_In folder (what was uploaded for delivery).</summary>
    public Task<List<JobFile>> ListUploadedFilesAsync(Job job) => WithSession(async () =>
    {
        var folder = await InFolderAsync(job);
        return PlunetParse.ParseFiles(Html.Parse(await GetStringAsync(PlunetParse.FilesUrl(folder), "Listing files")));
    });

    async Task<string> InFolderAsync(Job job)
    {
        if (UploadFolder(job) is { } f) return f;
        // unusual job number - ask the job popup
        var modal = await OpenModalAsync(job);
        try
        {
            return PlunetParse.ParseModal(modal.Doc, modal.Id).Folders.GetValueOrDefault("in")
                   ?? throw new PlunetException($"Could not find the upload folder of {job.Id}");
        }
        finally { await CloseModalAsync(modal); }
    }

    /// <summary>The job's work instructions (opens and closes the job popup).</summary>
    public Task<string> GetWorkInstructionsAsync(Job job) => WithSession(async () =>
    {
        var modal = await OpenModalAsync(job);
        try { return PlunetParse.WorkInstructions(modal.Doc, modal.Id); }
        finally { await CloseModalAsync(modal); }
    });

    // ================================================================== popup (work instructions + delivery)
    sealed class Modal(string id, HElement doc)
    {
        public readonly string Id = id;
        public readonly HElement Doc = doc;
    }

    async Task<Modal> OpenModalAsync(Job job)
    {
        var id = job.ModalId != "" ? job.ModalId : $"job_modal__{job.ProjektArt}_{job.Key}";
        var prm = job.ModalParams != "" ? job.ModalParams : PlunetParse.DefaultModalParams(job.Key, job.ProjektArt);
        var html = await GetStringAsync(PlunetParse.ModalUrl(id, prm), $"Opening job {job.Id}", AcceptJson, ListPage);
        var doc = Html.Parse(html);
        if (doc.ById(id) == null)
        {
            Dump($"modal_{job.Key}.html", html);
            throw new PlunetException($"Plunet did not return the job popup for {job.Id}");
        }
        return new Modal(id, doc);
    }

    async Task<(List<PlunetParse.AjaxAction> Actions, List<JsonElement> Messages)> AjaxAsync(
        Modal modal, string type, string value, JsonElement? parameters, JsonElement? relatives, string what)
    {
        var rel = relatives is { ValueKind: JsonValueKind.Array } ra
            ? ra.EnumerateArray().Select(e => e.GetString() ?? "").ToList()
            : [modal.Id];
        if (rel.Count == 0) rel.Add(modal.Id);
        var body = PlunetParse.BuildAjaxBody(type, value, parameters, rel, PlunetParse.CollectInputs(modal.Doc, rel[0]));
        var req = Req(HttpMethod.Post, Url("/ajaxGWT"), "application/json, text/javascript, */*; q=0.01", Url(ListPage));
        req.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        req.Headers.TryAddWithoutValidation("Origin", BaseUrl);
        // Plunet's csrfPrefilter adds the page's #csrf-nonce as a header to every jQuery request.
        // Without it Plunet answers 403 AND ends the session.
        req.Headers.TryAddWithoutValidation("CSRF_NONCE", Csrf);
        req.Content = new StringContent(body, Encoding.UTF8);
        req.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json; charset=UTF-8");
        using var r = await SendAsync(req, what);
        var text = await r.Content.ReadAsStringAsync();
        List<PlunetParse.AjaxAction> actions;
        try { actions = PlunetParse.ParseAjaxResponse(text); }
        catch (JsonException e)
        {
            Dump($"ajax_{type[..Math.Min(40, type.Length)]}.txt", text);
            throw new PlunetException($"{what}: unexpected answer from Plunet", e);
        }
        PlunetParse.ApplyActions(modal.Doc, actions);
        var msgs = PlunetParse.AjaxMessages(actions);
        if (msgs.Count > 0) Log.Info($"{type} messages: {string.Join(" | ", msgs.Select(m => m.GetRawText()))}");
        return (actions, msgs);
    }

    async Task CloseModalAsync(Modal modal)
    {
        var a = PlunetParse.CloseArgs(modal.Doc, modal.Id);
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            try
            {
                await AjaxAsync(modal, a[0].GetString()!, "CLOSE", a[3], a[4], "Closing job popup");
                return;
            }
            catch (PlunetException e) when (attempt == 1 && e.InnerException is HttpRequestException)
            {
                Log.Info($"closing popup {modal.Id}: {e.Message} - retrying once");
            }
            catch (Exception e)
            {
                Log.Error($"closing popup {modal.Id} failed", e);   // never hide the real result
                return;
            }
        }
    }

    // ================================================================== upload / delete
    public Task UploadAsync(Job job, string path, IProgress<(long Sent, long Total)>? progress) => WithSession(async () =>
    {
        var folder = await InFolderAsync(job);
        var (query, destination) = PlunetParse.UploadTarget(folder);
        var name = Path.GetFileName(path);
        var content = new UploadContent(path, "fileArray", progress);
        var req = Req(HttpMethod.Post, Url("/NewUpload?" + query), AcceptJson, Url("/ui/"));
        req.Headers.TryAddWithoutValidation("Origin", BaseUrl);
        req.Headers.TryAddWithoutValidation("X-Filename", PlunetParse.EncodeUriComponent(name));
        req.Headers.TryAddWithoutValidation("X-Destination", destination);
        req.Headers.TryAddWithoutValidation("X-Filesize", content.FileSize.ToString());
        req.Content = content;
        using var r = await SendAsync(req, $"Uploading {name}", TimeSpan.FromHours(4));
        var text = (await r.Content.ReadAsStringAsync()).Trim();
        if (!text.Equals("OK", StringComparison.OrdinalIgnoreCase))
        {
            Dump("upload_response.txt", text);
            var clean = Html.Clean(text);
            throw new PlunetException($"Plunet refused {name}: {clean[..Math.Min(200, clean.Length)]}");
        }
        return true;
    });

    public Task DeleteFileAsync(Job job, JobFile file) => WithSession(async () =>
    {
        var folder = await InFolderAsync(job);
        var page = Html.Parse(await GetStringAsync(PlunetParse.FilesUrl(folder), "Opening file list"));
        var form = PlunetParse.MainForm(page) ?? throw new PlunetException("File manager page not understood");
        var fields = PlunetParse.FormFields(form);
        foreach (var (k, v) in new (string, string)[]
                 {
                     ("CSRF_NONCE", Csrf), ("OUTDIR00", "0"), ("exit", ""), ("SelectTab", "OUTDIR04"),
                     ("SaveButton", ""), ("CheckXYZ", "Send"),
                 })
            PlunetParse.SetField(fields, k, v);
        fields.Add(new(file.CheckboxName, file.CheckboxValue));
        var after = Html.Parse(await PostFormAsync(FilesPage, $"Deleting {file.Name}", fields));
        if (PlunetParse.ParseFiles(after).Any(f => f.Name == file.Name))
            throw new PlunetException($"{file.Name} is still there - Plunet did not delete it");
        return true;
    });

    // ================================================================== deliver
    /// <summary>Final delivery through the job popup, then verified by the job's status in the job list.</summary>
    public async Task DeliverAsync(Job job, string comment)
    {
        await EnsureAsync();
        var modal = await OpenModalAsync(job);
        try
        {
            var args = PlunetParse.FindFinalDeliveryArgs(modal.Doc, modal.Id);
            if (args == null)   // switch to the DELIVERY tab first
            {
                var tab = PlunetParse.FindTabArgs(modal.Doc, modal.Id);
                if (tab != null)
                    await AjaxAsync(modal, tab[0].GetString()!, tab[1].GetString()!, tab[3], tab[4], "Opening delivery tab");
                else
                    await AjaxAsync(modal, $"change{modal.Id}", "5", null, null, "Opening delivery tab");
                args = PlunetParse.FindFinalDeliveryArgs(modal.Doc, modal.Id);
            }
            if (args == null)
                throw new PlunetException(
                    $"{job.Id}: Plunet shows no 'Final delivery' button (status '{job.Status}') - it may already be delivered");
            var memo = modal.Doc.Elements("textarea").FirstOrDefault(t => t.Attr("name") == PlunetParse.DeliveryMemoField);
            if (memo != null) memo.SetRawText(comment ?? "");
            else if (!string.IsNullOrEmpty(comment)) Log.Info($"{job.Id}: no delivery comment field found, comment not sent");

            var (actions, msgs) = await AjaxAsync(modal, args[0].GetString()!, args[1].GetString()!, args[3], args[4],
                $"Delivering {job.Id}");
            Dump($"deliver_{job.Key}_response.json",
                JsonSerializer.Serialize(actions, new JsonSerializerOptions { WriteIndented = true }));
            var errors = msgs.Where(PlunetParse.MessageIsError).Select(PlunetParse.MessageText).ToList();
            if (errors.Count > 0) throw new PlunetException("Plunet: " + string.Join("; ", errors));
        }
        finally { await CloseModalAsync(modal); }

        // verify with the job's status in the job list
        var now = (await ListAllJobsAsync()).FirstOrDefault(j => j.Key == job.Key);
        Log.Info($"deliver {job.Id}: status '{job.Status}' -> '{now?.Status ?? "(not in list)"}'");
        if (now != null && PlunetParse.DeliverableStatuses.Any(now.Status.ToLowerInvariant().Contains))
            throw new PlunetException(
                $"Plunet did not confirm the delivery of {job.Id} (status is still '{now.Status}'). Please check the job in Plunet.");
    }
}

/// <summary>Single-file multipart/form-data body (raw UTF-8 file name, like browsers) with progress.</summary>
sealed class UploadContent : HttpContent
{
    readonly string path;
    readonly byte[] head, tail;
    readonly IProgress<(long, long)>? progress;
    public readonly long FileSize;

    public UploadContent(string path, string field, IProgress<(long, long)>? progress)
    {
        this.path = path;
        this.progress = progress;
        var boundary = "----PlunetUploader" + Guid.NewGuid().ToString("N")[..24];
        var name = Path.GetFileName(path).Replace("\"", "%22").Replace("\r", "%0D").Replace("\n", "%0A");
        head = Encoding.UTF8.GetBytes($"--{boundary}\r\nContent-Disposition: form-data; name=\"{field}\"; " +
                                      $"filename=\"{name}\"\r\nContent-Type: {MimeType(name)}\r\n\r\n");
        tail = Encoding.ASCII.GetBytes($"\r\n--{boundary}--\r\n");
        FileSize = new FileInfo(path).Length;
        Headers.TryAddWithoutValidation("Content-Type", $"multipart/form-data; boundary={boundary}");
    }

    static string MimeType(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".txt" => "text/plain", ".pdf" => "application/pdf", ".zip" => "application/x-zip-compressed",
        ".7z" => "application/x-7z-compressed", ".xml" or ".xliff" or ".xlf" or ".sdlxliff" or ".mqxliff" => "text/xml",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        ".json" => "application/json", ".csv" => "text/csv", ".htm" or ".html" => "text/html",
        ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg",
        _ => "application/octet-stream",
    };

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
    {
        long total = head.Length + FileSize + tail.Length, sent = 0;
        await stream.WriteAsync(head, ct);
        sent += head.Length;
        progress?.Report((sent, total));
        await using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, true))
        {
            var buf = new byte[1 << 16];
            int n;
            while ((n = await fs.ReadAsync(buf, ct)) > 0)
            {
                await stream.WriteAsync(buf.AsMemory(0, n), ct);
                sent += n;
                progress?.Report((sent, total));
            }
        }
        await stream.WriteAsync(tail, ct);
        progress?.Report((total, total));
    }

    protected override bool TryComputeLength(out long length)
    {
        length = head.Length + FileSize + tail.Length;
        return true;
    }
}
