namespace PlunetUploader;

public sealed record JobTab(string Key, string Title, int? Count)
{
    public string Label => Count is > 0 ? $"{Title} ({Count})" : Title;
}

public sealed class Job
{
    public string Id = "";            // job number shown in Plunet, e.g. O-2026-28437-LMT-004
    public string Key = "";           // internal job id, e.g. 445402
    public string Name = "";          // "Description" column
    public string Status = "";
    public DateTime? Due;
    public bool DueHasTime = true;
    public string ModalId = "";       // job_modal__3_445402
    public string ModalParams = "";   // url-encoded JSON from the list link
    public string ProjektArt = "3";
    public string Contact = "", Start = "", DueText = "", NetQuantity = "", WorkVolume = "", FinalPrice = "";

    public string DueDisplay => Due is null ? "" : Due.Value.ToString(DueHasTime ? "yyyy-MM-dd  HH:mm" : "yyyy-MM-dd");
}

public sealed class JobFile
{
    public string Name = "";
    public long? Size;
    public string Date = "";
    public string Href = "";
    public string CheckboxName = "";
    public string CheckboxValue = "";
}

public sealed class JobDetails
{
    public required Job Job;
    public string Description = "", ContactPerson = "", StartDate = "", DueDate = "", NetQuantity = "",
        FinalPrice = "", Status = "";
    public List<KeyValuePair<string, string>> Misc = [];
    public List<JobFile> Files = [];
    public bool CanUpload = true, CanDeliver = true;
}

public class PlunetException(string message, Exception? inner = null) : Exception(message, inner);

public sealed class NotLoggedInException(string message) : PlunetException(message);
