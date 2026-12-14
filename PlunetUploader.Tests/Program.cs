// Test runner for PlunetUploader.
//   PlunetUploader.Tests --capture <captures/stamp> [--url <fake plunet url>] [--out <png>]
// The fake server is tests/dotnet_fake_server.py (it starts this program itself).
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PlunetUploader;

static class TestMain
{
    static int failures;

    static void Check(bool ok, string what)
    {
        Console.WriteLine((ok ? "  ok   " : "  FAIL ") + what);
        if (!ok) failures++;
    }

    [STAThread]
    static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        // never write logs/dumps/settings into the real %LOCALAPPDATA%\PlunetUploader
        Environment.SetEnvironmentVariable("PLUNETUPLOADER_HOME", Path.Combine(Path.GetTempPath(), "plunet_dotnet_test_home"));
        string Arg(string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault() ?? "";
        var capture = Arg("--capture");
        var url = Arg("--url");
        var outPng = Arg("--out");
        var modalSample = Arg("--modal-sample");
        try
        {
            Console.WriteLine("== parsers against the captured pages");
            ParserTests(capture);
            if (modalSample != "" && File.Exists(modalSample))
            {
                var page = Html.Parse(File.ReadAllText(modalSample, Encoding.UTF8));
                var mid = page.Descendants().First(e => e.Id.StartsWith("job_modal__") && e.Id.Count(c => c == '_') == 4).Id;
                var wi = PlunetParse.WorkInstructions(page, mid);
                Check(wi.StartsWith("MS_16719_F3_13162") && wi.Contains("SCOPE:") && wi.Contains("\n\nCONTENT:") && !wi.Contains("\n\n\n"),
                    $"work instructions from your saved job page ({mid}): {wi.Length} chars, {wi.Split('\n').Length} lines");
            }
            if (url != "")
            {
                Console.WriteLine("== client against the fake Plunet server");
                Task.Run(() => ClientTests(url)).GetAwaiter().GetResult();
                Console.WriteLine("== real window against the fake Plunet server");
                UiTest(url, outPng);
            }
        }
        catch (Exception e)
        {
            Console.WriteLine("  FAIL exception: " + e);
            failures++;
        }
        Console.WriteLine(failures == 0 ? "\nRESULT: PASS" : $"\nRESULT: FAIL ({failures})");
        return failures == 0 ? 0 : 1;
    }

    // ================================================================== parsers
    static HElement Page(string capture, string name) =>
        Html.Parse(File.ReadAllText(Path.Combine(capture, name.Contains('_') ? "dom" : "bodies", name), Encoding.UTF8));

    static void ParserTests(string cap)
    {
        var inProgress = Page(cap, "a01e68b8bc62f949.html");
        var tabs = PlunetParse.ChooseTabs(PlunetParse.ParseCategories(inProgress));
        Check(string.Join("|", tabs.Select(t => t.Label)) == "All (194)|In progress (18)|Delivered (176)|Approved",
            "tabs: " + string.Join(", ", tabs.Select(t => t.Label)));
        foreach (var (file, n) in new[] { ("a01e68b8bc62f949.html", 18), ("e8024c18fe3dc106.html", 194),
                     ("ad90ad55932b6d67.html", 176), ("6003c590c7c8a501.html", 0) })
        {
            var rows = PlunetParse.ParseJobRows(Page(cap, file));
            Check(rows.Count == n, $"{file}: {rows.Count} job rows (expected {n})");
        }
        var job = PlunetParse.ParseJobRows(inProgress).First(j => j.Key == "445402");
        Check(job.Id == "O-2026-28437-LMT-004" && job.Status == "Overdue" && job.Due == new DateTime(2026, 11, 2, 23, 0, 0)
              && job.ModalId == "job_modal__3_445402" && job.FinalPrice == "10.39 CNY",
            $"job row: {job.Id} {job.Status} {job.Due:yyyy-MM-dd HH:mm} {job.FinalPrice}");
        var form = PlunetParse.FormFields(PlunetParse.MainForm(inProgress)!);
        Check(string.Join(",", form.Select(f => f.Key)) ==
              "CSRF_NONCE,captionItem,captionItem,TJ04,+inp+OJSS002,+inp+OJSS001,OutTab1OTP4,+inp+OutTab1OTP3," +
              "lastFocusedElementID,LangFlag,exit,SelectTab,ContentBox,OpenContentBox,LoginPressed,SaveButton,CheckXYZ," +
              "skipGet,yOffsetScroll,xOffsetScroll,anchor", "list form fields identical to the browser's");
        Check(form.First(f => f.Key == "OutTab1OTP4").Value == "250", "rows-per-page select read (250)");

        var modalDoc = Page(cap, "88ad050cb8aa33ae.html");
        var info = PlunetParse.ParseModal(modalDoc, "job_modal__3_445402");
        Check(info.Status == "Overdue" && info.Get("Contact person for job") == "Hou, Leo" &&
              info.Email == "leo.hou@successglo.com", $"popup: {info.Status}, {info.Get("Contact person for job")}, {info.Email}");
        Check(info.Get("Start date") == "11/02/2026 4:45下午" && info.Get("Net quantity") == "58 Words" &&
              info.Get("Job types") == "General MTPE", "popup fields");
        Check(info.Folders.GetValueOrDefault("in") == "/order/O-2026-28437/_LMT/004/!_In" && info.FolderCounts["out"] == 1,
            "popup folders");
        Check(string.Join("/", info.Languages.Select(l => l.Value)) == "English (USA)/Japanese", "languages");
        var close = PlunetParse.CloseArgs(modalDoc, "job_modal__3_445402");
        Check(close[0].GetString() == "modal-closejob_modal__3_445402", "close arguments");
        var tab = PlunetParse.FindTabArgs(modalDoc, "job_modal__3_445402")!;
        Check(tab[0].GetString() == "changejob_modal__3_445402" && tab[1].GetString() == "5", "delivery tab arguments");
        var inputs = PlunetParse.CollectInputs(modalDoc, "job_modal__3_445402");
        Check(inputs.Count == 1 && inputs[0].Key == "+inp+modal_JGegen", "popup inputs");

        var deliverDoc = Page(cap, "15_deliver_page_p0_f1.html");
        var dargs = PlunetParse.FindFinalDeliveryArgs(deliverDoc, "job_modal__3_445402")!;
        Check(dargs[0].GetString() == "DeliveryMod_01job_modal__3_445402" && dargs[1].GetString() == "JobJobEndLieferung",
            "final delivery button found");
        var dIn = PlunetParse.CollectInputs(deliverDoc, "job_modal__3_445402");
        Check(dIn.Any(k => k.Key == "+inp+JobLieferMemo"), "delivery comment field found");

        var files = PlunetParse.ParseFiles(Page(cap, "8486047d0071cf99.html"));
        Check(string.Join(",", files.Select(f => f.Name)) == "settings.json,tmadd.7z,tmadd.01.7z" && files[0].Size == 869 &&
              files[0].Date == "2026-11-16 19:08" && files[0].CheckboxName == "ChkFDirAnzeigesettings.json",
            "file manager listing");

        var (q, dest) = PlunetParse.UploadTarget("/order/O-2026-28437/_LMT/004/!_In");
        Check(q == "consumer-name=FileSystem&consumer-params=%7B%22uploadto%22%3A%22%255Corder%255CO-2026-28437%255C_LMT%255C004%255C%21_In%22%7D",
            "upload query identical to the recorded browser request");
        Check(dest == "{\"uploadto\":\"%5Corder%5CO-2026-28437%5C_LMT%5C004%5C!_In\"}", "X-Destination identical");
        var body = PlunetParse.BuildAjaxBody("T", "V", null, ["rel"], [new("+inp+JobLieferMemo", "日本語 & done")]);
        using var bj = JsonDocument.Parse(Uri.UnescapeDataString(body));
        Check(bj.RootElement.GetProperty("data").GetProperty("+inp+JobLieferMemo").GetString() == "日本語 & done" &&
              bj.RootElement.GetProperty("type").GetString() == "T", "ajax body round trip");
        Check(PlunetParse.NormalizeDate("11/13/2026 2:30 下午") == "2026-11-13 14:30" &&
              PlunetParse.NormalizeDate("11/18/2026 11:00 上午") == "2026-11-18 11:00" &&
              PlunetParse.NormalizeDate("11/16/2026") == "2026-11-16" && PlunetParse.NormalizeDate("18.11.2026 09:05") == "2026-11-18 09:05",
            "date parsing (上午/下午, date only, German)");
        Check(PlunetParse.ParseSize("272.56 kB") == 279101, "size parsing");
    }

    // ================================================================== client vs fake server
    const string User = "translator@example.com", Password = "pässwörd-123";

    static async Task<JsonElement> Control(string url, string cmd)
    {
        using var h = new HttpClient();
        var s = await h.GetStringAsync(url + cmd);
        return JsonDocument.Parse(s).RootElement.Clone();
    }

    static async Task ClientTests(string url)
    {
        await Control(url, "/__reset");
        using var c = new PlunetClient();
        try
        {
            await c.ConnectAsync(url, User, "wrong");
            Check(false, "wrong password must fail");
        }
        catch (PlunetException e) { Check(e.Message.Contains("Invalid user name or password"), "wrong password rejected: " + e.Message); }

        var who = await c.ConnectAsync(url + "/ui/#/home/dashboard", User, Password);
        Check(who == User && c.Csrf == "CSRFTOKEN0123456789", "login (RSA-encrypted password) + CSRF token");

        var all = await c.ListAllJobsAsync();
        var st = await Control(url, "/__state");
        Check(all.Count == 194 && st.GetProperty("list_posts").GetArrayLength() == 1 &&
              st.GetProperty("list_posts")[0].GetString() == "FDJob011", $"ONE list request for all jobs ({all.Count} jobs)");
        int inProgress = all.Count(j => j.Status is "In progress" or "Overdue"), delivered = all.Count(j => j.Status == "Delivered");
        Check(inProgress == 18 && delivered == 176, $"statuses: in progress/overdue {inProgress}, delivered {delivered}");
        var job = all.First(j => j.Key == "445402");

        var d = PlunetClient.BasicDetails(job);
        Check(d.ContactPerson == "Hou, Leo" && d.StartDate == "2026-11-02 16:45" && d.DueDate == "2026-11-02 23:00" &&
              d.NetQuantity == "58 Words" && d.FinalPrice == "10.39 CNY" && d.Status == "Overdue" && d.CanDeliver && d.CanUpload,
            $"details from the job row: {d.ContactPerson} | {d.StartDate} | {d.DueDate} | {d.NetQuantity} | {d.FinalPrice} | {d.Status}");
        Check(d.Misc.Any(m => m.Key == "Upload folder" && m.Value == "/order/O-2026-28437/_LMT/004/!_In"), "upload folder from job no.");
        var files = await c.ListUploadedFilesAsync(job);
        Check(string.Join(",", files.Select(f => f.Name)) == "settings.json,tmadd.7z,tmadd.01.7z", "uploaded files listed");
        st = await Control(url, "/__state");
        Check(st.GetProperty("ajax").GetArrayLength() == 0, "browsing jobs opens no popup");

        var tmp = Path.Combine(Path.GetTempPath(), "plunet_dotnet_test");
        Directory.CreateDirectory(tmp);
        var file = Path.Combine(tmp, "訳文_最終版 (v2).xlsx");
        var payload = Enumerable.Range(0, 300_000).Select(i => (byte)(i * 7)).ToArray();
        File.WriteAllBytes(file, payload);
        var reports = new List<(long, long)>();
        await c.UploadAsync(job, file, new SyncProgress(p => reports.Add(p)));
        st = await Control(url, "/__state");
        var up = st.GetProperty("uploads")[0];
        Check(up[0].GetString() == Path.GetFileName(file) && up[1].GetInt32() == payload.Length &&
              up[2].GetString() == Convert.ToHexStringLower(SHA256.HashData(payload)), "upload: Japanese name, size and content intact");
        Check(reports.Count > 2 && reports[^1].Item1 == reports[^1].Item2, $"upload progress ({reports.Count} reports)");

        await c.DeleteFileAsync(job, files.First(f => f.Name == "settings.json"));
        Check((await Control(url, "/__state")).GetProperty("deleted").GetBoolean(), "delete file");

        await Control(url, "/__mode?m=reject");
        try
        {
            await c.DeliverAsync(job, "x");
            Check(false, "rejected delivery must fail");
        }
        catch (PlunetException e) { Check(e.Message.Contains("Please upload the target files first"), "Plunet's rejection shown: " + e.Message); }
        await Control(url, "/__mode?m=ignore");
        try
        {
            await c.DeliverAsync(job, "");
            Check(false, "unconfirmed delivery must fail");
        }
        catch (PlunetException e) { Check(e.Message.Contains("did not confirm"), "unconfirmed delivery detected (job status in the list unchanged)"); }

        await Control(url, "/__mode?m=normal");
        await Control(url, "/__clearajax");
        await c.DeliverAsync(job, "All done.\n日本語のコメント");
        st = await Control(url, "/__state");
        var seq = st.GetProperty("ajax").EnumerateArray().Select(a => $"{a[0].GetString()}:{a[1].GetString()}").ToList();
        Check(seq.SequenceEqual(["changejob_modal__3_445402:5", "DeliveryMod_01job_modal__3_445402:JobJobEndLieferung",
            "modal-closejob_modal__3_445402:CLOSE"]), "deliver sequence: " + string.Join(" > ", seq));
        Check(st.GetProperty("ajax")[1][2].GetString() == "All done.\n日本語のコメント", "delivery comment sent");
        Check(st.GetProperty("delivered").GetBoolean(), "server marked the job delivered");
        Check(st.GetProperty("csrf_violations").GetInt32() == 0, "every /ajaxGWT call carried the CSRF_NONCE header");
        var after = (await c.ListAllJobsAsync()).First(j => j.Key == "445402");
        Check(after.Status == "Delivered", "job list shows the job as Delivered");

        // Plunet ends the session (like after a CSRF error): requests are redirected to /ui/
        int logins = st.GetProperty("logins").GetInt32();
        await Control(url, "/__expire");
        var again = await c.ListAllJobsAsync();      // no ForceSessionCheck: the redirect itself must be noticed
        st = await Control(url, "/__state");
        Check(again.Count == 194 && st.GetProperty("logins").GetInt32() == logins + 1 && st.GetProperty("redirects").GetInt32() >= 1,
            "session ended by Plunet (redirect) -> noticed, logged in again, list reloaded");
    }

    sealed class SyncProgress(Action<(long, long)> report) : IProgress<(long Sent, long Total)>
    {
        public void Report((long Sent, long Total) value) => report(value);
    }

    // ================================================================== UI
    // The window runs inside a real Application.Run message loop (like the app), and the test is an async
    // script on the UI thread. (Pumping with Application.DoEvents would drop the WinForms synchronization
    // context and run the window's code on thread-pool threads - not what the real app does.)
    static void UiTest(string url, string outPng)
    {
        Control(url, "/__reset").GetAwaiter().GetResult();
        var home = Path.Combine(Path.GetTempPath(), "plunet_dotnet_ui_home");
        if (Directory.Exists(home)) Directory.Delete(home, true);
        Environment.SetEnvironmentVariable("PLUNETUPLOADER_HOME", home);   // never touch the real settings
        var s = new Settings { Url = url, User = User, Remember = true, LastTab = "In progress" };
        s.Password = Password;
        s.Save();
        var saved = File.ReadAllText(AppPaths.SettingsFile);
        Check(!saved.Contains(Password) && saved.Contains("ProtectedPassword") && Settings.Load().Password == Password,
            "settings.json stores only the DPAPI-encrypted password");

        Application.EnableVisualStyles();
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        var form = new MainForm
        {
            StartPosition = FormStartPosition.Manual, Location = new Point(-30000, -30000), ShowInTaskbar = false,
            Size = new Size(1500, 900),
        };
        var watchdog = new System.Windows.Forms.Timer { Interval = 120_000 };
        watchdog.Tick += (_, _) =>
        {
            Check(false, "UI script timed out (a dialog was probably shown)");
            Environment.Exit(1);
        };
        watchdog.Start();
        form.Shown += async (_, _) =>
        {
            try { await UiScript(form, url, outPng); }
            catch (Exception e) { Check(false, "UI script exception: " + e); }
            await WaitFor(() => form.PendingTasks == 0, 30);
            form.Close();
        };
        Application.Run(form);
    }

    static async Task<bool> WaitFor(Func<bool> cond, int seconds)
    {
        var end = DateTime.Now.AddSeconds(seconds);
        while (DateTime.Now < end)
        {
            if (cond()) return true;
            await Task.Delay(20);
        }
        return cond();
    }

    static async Task<bool> WaitForAsync(Func<Task<bool>> cond, int seconds)
    {
        var end = DateTime.Now.AddSeconds(seconds);
        while (DateTime.Now < end)
        {
            if (await cond()) return true;
            await Task.Delay(50);
        }
        return await cond();
    }

    static async Task UiScript(MainForm form, string url, string outPng)
    {
        Check(SynchronizationContext.Current is WindowsFormsSynchronizationContext, "test runs on the UI thread with the WinForms context");
        Check(await WaitFor(() => form.Grid.Rows.Count == 18, 30), $"window auto-logged in, 'In progress' tab shows 18 jobs ({form.Grid.Rows.Count})");
        Check(string.Join("|", form.TabStrip.TabPages.Cast<TabPage>().Select(p => p.Text)) ==
              "All (194)|In progress (18)|Delivered (176)|Approved (0)", "tabs built locally from job status: " +
              string.Join(", ", form.TabStrip.TabPages.Cast<TabPage>().Select(p => p.Text)));
        var postsBefore = (await Control(url, "/__state")).GetProperty("list_posts").GetArrayLength();
        foreach (var (idx, n) in new[] { (2, 176), (0, 194), (3, 0), (1, 18) })
        {
            form.TabStrip.SelectedIndex = idx;
            Check(form.Grid.Rows.Count == n, $"click tab '{form.TabStrip.TabPages[idx].Text}' -> {form.Grid.Rows.Count} rows (instant)");
        }
        Check((await Control(url, "/__state")).GetProperty("list_posts").GetArrayLength() == postsBefore, "switching tabs makes no request");

        DataGridViewRow Row445402() => form.Grid.Rows.Cast<DataGridViewRow>().First(r => ((Job)r.Tag!).Key == "445402");
        form.Grid.ClearSelection();
        Row445402().Selected = true;
        Check(form.Fields["contact"].Text == "Hou, Leo" && form.Fields["due"].Text == "2026-11-02 23:00",
            "details shown instantly from the job list");
        Check(await WaitFor(() => form.TxtDescription.Text.StartsWith("SCOPE:"), 20) &&
              form.TxtDescription.Text.Replace("\r\n", "\n") == "SCOPE:\n\n100% matches are in scope.\n\n• Keep tags 「日本語」 & <b>bold</b> as is",
            "Description box shows the work instructions from the job popup");
        var gets1 = (await Control(url, "/__state")).GetProperty("modal_gets").GetInt32();
        form.Grid.ClearSelection();
        form.Grid.Rows[0].Selected = true;
        await Task.Delay(400);
        form.Grid.ClearSelection();
        Row445402().Selected = true;
        await WaitFor(() => form.PendingTasks == 0, 20);
        var stWi = await Control(url, "/__state");
        Check(form.TxtDescription.Text.StartsWith("SCOPE:") && stWi.GetProperty("modal_gets").GetInt32() <= gets1 + 1,
            "clicking the job again uses the cached instructions");
        Check(form.TxtDescription.DetectUrls &&
              MainForm.SafeLink("https://cloud.memsource.com/web/project2/show/hpKz8No0OfNCnirKT2xqw0") == "https://cloud.memsource.com/web/project2/show/hpKz8No0OfNCnirKT2xqw0" &&
              MainForm.SafeLink("www.example.com") == "https://www.example.com/" &&
              MainForm.SafeLink("https://example.com/a.") == "https://example.com/a" &&
              MainForm.SafeLink("file:///C:/Windows/notepad.exe") == null &&
              MainForm.SafeLink("javascript:alert(1)") == null,
            "links in the description are clickable; only http(s)/www links are opened");
        Check(stWi.GetProperty("ajax").EnumerateArray().Count(a => a[1].GetString() == "CLOSE") == stWi.GetProperty("modal_gets").GetInt32() &&
              stWi.GetProperty("csrf_violations").GetInt32() == 0, "every popup opened for instructions was closed (with CSRF header)");
        bool FilesShown() => form.LvFiles.Items.Count == 3 && form.LvFiles.Items.Cast<ListViewItem>().All(i => i.Tag is JobFile);
        Check(await WaitFor(FilesShown, 30), $"file list loaded ({form.LvFiles.Items.Count} files)");

        // ---- layout: details pane full height, Activity under the grid with its width, lists sized in rows
        double VisibleRows(ListView lv)
        {
            if (lv.Items.Count == 0) return -1;
            lv.EnsureVisible(0);
            var r = lv.GetItemRect(0);                      // top = header height
            return (lv.ClientSize.Height - r.Top) / (double)r.Height;
        }
        double miscRows = VisibleRows(form.LvMisc), fileRows = VisibleRows(form.LvFiles);
        Check(miscRows == MainForm.MiscLines && fileRows == MainForm.FileLines,
            $"'Other information' shows exactly {MainForm.MiscLines} rows ({miscRows}), 'Uploaded files' exactly {MainForm.FileLines} ({fileRows})");
        Rectangle ScreenRect(Control c) => c.Parent!.RectangleToScreen(c.Bounds);
        Rectangle grid = ScreenRect(form.Grid), tabs = ScreenRect(form.TabStrip), act = ScreenRect(form.LvActivity.Parent!),
                  det = ScreenRect(form.DetailsTable), desc = ScreenRect(form.TxtDescription.Parent!);
        Check(act.Left == grid.Left && act.Width == grid.Width && act.Top > grid.Bottom,
            $"Activity list is under the job grid with the same width ({act} / {grid})");
        Check(det.Left > grid.Right && det.Top <= tabs.Top && det.Bottom >= act.Bottom,
            $"details pane spans the whole height ({det}; tabs top {tabs.Top}, activity bottom {act.Bottom})");
        Check(desc.Height > det.Height / 3, $"description box gets the spare height ({desc.Height} of {det.Height})");

        // ---- drop = immediate upload (a dialog here would block this script -> watchdog)
        var notes = new List<string>();
        form.Notify = (title, text) => notes.Add(title);
        string ActivityStatus(int i) => i < form.LvActivity.Items.Count ? form.LvActivity.Items[i].SubItems[4].Text : "(none)";
        var job = (Job)Row445402().Tag!;
        var dir = Path.Combine(Path.GetTempPath(), "plunet_dotnet_ui_files");
        Directory.CreateDirectory(dir);
        var f1 = Path.Combine(dir, "drop_test.docx");
        File.WriteAllBytes(f1, new byte[12345]);
        int before = form.LvActivity.Items.Count;
        form.StartUpload([f1], [job]);
        Check(await WaitForAsync(async () => (await Control(url, "/__state")).GetProperty("uploads").GetArrayLength() == 1 &&
                                             ActivityStatus(before).StartsWith("Done"), 20),
            $"dropped file uploaded immediately, no confirmation ({ActivityStatus(before)})");

        var dup = Path.Combine(dir, "tmadd.7z");
        File.WriteAllBytes(dup, new byte[100]);
        await WaitFor(() => form.PendingTasks == 0 && FilesShown(), 20);   // file list reloaded after the upload
        before = form.LvActivity.Items.Count;
        form.StartUpload([dup], [job]);
        Check(await WaitFor(() => ActivityStatus(before).StartsWith("Done"), 20) && ActivityStatus(before).Contains("Plunet keeps both"),
            $"same-named file: uploaded, with a note that Plunet keeps both copies ({ActivityStatus(before)})");

        // ---- upload fails, Deliver pressed right after: delivery must be skipped
        await Control(url, "/__mode?m=uploadfail");
        before = form.LvActivity.Items.Count;
        form.StartUpload([f1], [job]);
        form.DeliverJobs([job]);
        Check(await WaitFor(() => ActivityStatus(before + 1).StartsWith("Skipped"), 20),
            $"upload failed -> queued delivery skipped ({ActivityStatus(before)} / {ActivityStatus(before + 1)})");
        var st2 = await Control(url, "/__state");
        Check(!st2.GetProperty("delivered").GetBoolean() && !st2.GetProperty("ajax").EnumerateArray().Any(a => a[1].GetString() == "JobJobEndLieferung"),
            "nothing was sent to Plunet's delivery");
        Check(notes.Contains("Some jobs were not delivered"), "user told which job was not delivered");
        await Control(url, "/__mode?m=normal");
        await WaitFor(() => form.PendingTasks == 0, 20);

        // ---- Deliver = immediate (no confirmation, no comment); double click is caught
        form.Grid.ClearSelection();
        Row445402().Selected = true;
        before = form.LvActivity.Items.Count;
        form.DeliverSelection();
        form.DeliverSelection();
        Check(ActivityStatus(before + 1).Contains("already queued"), $"second click skipped ({ActivityStatus(before + 1)})");
        Check(await WaitFor(() => ActivityStatus(before).StartsWith("Done"), 30), $"delivered right away, no dialog ({ActivityStatus(before)})");
        var st3 = await Control(url, "/__state");
        Check(st3.GetProperty("delivered").GetBoolean() &&
              st3.GetProperty("ajax").EnumerateArray().Any(a => a[1].GetString() == "JobJobEndLieferung" &&
                                                                 (a[2].ValueKind == JsonValueKind.Null || a[2].GetString() == "")),
            "Plunet got the final delivery, with an empty delivery comment");
        Check(await WaitFor(() => form.PendingTasks == 0 && form.TabStrip.TabPages[1].Text == "In progress (17)" &&
                                  form.TabStrip.TabPages[2].Text == "Delivered (177)" && form.Grid.Rows.Count == 17, 20),
            $"list refreshed after delivery: {form.TabStrip.TabPages[1].Text}, {form.TabStrip.TabPages[2].Text}, {form.Grid.Rows.Count} rows");

        form.TabStrip.SelectedIndex = 2;   // Delivered
        form.Grid.ClearSelection();
        Row445402().Selected = true;
        var delivered = (Job)Row445402().Tag!;
        int DeliverCalls(JsonElement st) => st.GetProperty("ajax").EnumerateArray().Count(a => a[1].GetString() == "JobJobEndLieferung");
        int ajaxBefore = DeliverCalls(st3);
        before = form.LvActivity.Items.Count;
        form.DeliverSelection();
        await Task.Delay(500);
        Check(delivered.Status == "Delivered" && ActivityStatus(before).StartsWith("Skipped") &&
              DeliverCalls(await Control(url, "/__state")) == ajaxBefore,
            $"already delivered job skipped locally, nothing sent ({ActivityStatus(before)})");

        await Task.Delay(300);
        if (outPng != "")
        {
            form.TabStrip.SelectedIndex = 1;
            await Task.Delay(300);
            using var bmp = new Bitmap(form.Width, form.Height);
            form.DrawToBitmap(bmp, new Rectangle(Point.Empty, form.Size));
            bmp.Save(outPng);
            Console.WriteLine("  screenshot: " + outPng);
        }
    }
}
