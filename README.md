# Plunet Uploader (.NET WinForms)

The same app as the Python version one folder up: Plunet job tabs, a sortable job list, job details,
drag & drop upload to one or many jobs, and one-click (batch) delivery. This version uses plain WinForms
and has **no third-party dependencies**.

| | |
|---|---|
| Output | `publish\PlunetUploader.exe`: one file, ~350 KB |
| Needs | Windows 10/11 x64 + **.NET 10 Desktop Runtime** (already on this PC; free download from Microsoft for other PCs) |
| No runtime at all? | `build.bat standalone`: one ~47 MB exe that runs on any Windows 10/11 x64 |
| NuGet packages | none: HTTP, JSON, RSA and DPAPI come from .NET itself; HTML is parsed by a small built-in parser (`Html.cs`) |
| Memory | ~90 MB while running |

## Build

```
build.bat              -> publish\PlunetUploader.exe   (framework-dependent, ~350 KB)
build.bat standalone   -> publish\PlunetUploader.exe   (self-contained, ~47 MB)
test.bat               -> runs the tests against a fake Plunet built from ..\captures
```
Requires the .NET 10 SDK to build.

## Use

Start `PlunetUploader.exe`, enter the Plunet address, user name and password.
*Remember password* stores it encrypted for your Windows account (DPAPI).

* **Tabs** are computed locally from each job's status: All / In progress (incl. Overdue) / Delivered / Approved,
  plus one tab for any other status that appears (e.g. "Approved ready to invoice"). The app fetches the job list
  once (F5 to refresh); switching tabs is instant and makes no request. Job details come from the same list.
* The big **Description** box shows the job's **Work instructions** (the "Comment" in the popup's Work instructions
  section). When you click a job, its popup is read once in the background (and closed again) and the result is
  cached; the "Uploaded files" box is loaded the same way. F5 clears these caches.
* **Layout**: job list with the Activity list below it on the left; job details over the full height on the right.
  *Other information* shows 5 rows and *Uploaded files* 3 rows (scroll for more); all remaining height goes to the Description.
* **Click a column header** to sort. **Ctrl/Shift-click** to select several jobs.
* **Drag files from Explorer**
  * onto a selected job: the files go to all selected jobs
  * onto another job: the files go to that job only
  * onto the right-hand pane: the files go to the selected job(s)
* Uploads start **immediately** when files are dropped (or picked with *Upload files...* / Ctrl+U), with no confirmation.
  A wrong file can be removed with *Delete selected file*. If a file with the same name is already in the job, Plunet keeps
  both (the new one gets a number, e.g. `name.01.ext`); the Activity list notes this.
* **Deliver** (button / Ctrl+Shift+D / right-click) does the *Final delivery* of all selected jobs **immediately**, with
  no confirmation and no delivery comment.
  Everything runs one step at a time, so a delivery clicked while uploads are still running waits for them.
  A job is **skipped** (shown as "Skipped" in the Activity list, nothing is sent) when:
  * one of its uploads queued before the delivery failed,
  * its status can't be delivered (e.g. already *Delivered*, which also catches double clicks),
  * a delivery of it is already queued,
  * its upload folder is known to be empty and nothing was uploaded in this session.

  Afterwards the app re-reads the job status to make sure Plunet accepted the delivery.
* Shortcuts: F5 refresh, Ctrl+U upload, Ctrl+F filter. Right-click a job: copy job IDs, reload details.

Settings, log and Plunet's answers to deliveries: `%LOCALAPPDATA%\PlunetUploader\`
(`settings.json`, `app.log`, `plunet\`).

## Code

```
PlunetUploader/
  Program.cs          entry point, crash logging
  MainForm.cs         main window (tabs, grid, details, activity list, batch upload/deliver)
  Dialogs.cs          login window
  PlunetClient.cs     HTTP conversation with Plunet (login, list, popup, upload, delete, deliver)
  PlunetParse.cs      parsing of Plunet's pages and building of its requests (no network)
  Html.cs             tiny tolerant HTML parser
  Infrastructure.cs   settings, log, DPAPI, serial task queue
  Models.cs
PlunetUploader.Tests/ parser tests + client tests + window test (driven by ..\tests\dotnet_fake_server.py)
```

How each Plunet action is performed is described in the README one folder up ("How it talks to Plunet").
