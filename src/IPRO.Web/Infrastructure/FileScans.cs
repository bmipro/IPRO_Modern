using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Utility;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Infrastructure;

// 767 (decision 70): may this file be opened? The one place the four downloads and the lists ask. A file stored while
// scanning is on waits for the scanner's answer; FileScanJob collects the answers, and a page or a download asks for the
// answer itself, so nobody waits for the job. "Infected" is recorded by the job alone, which tells the people concerned:
// here an infected file is only refused, and handed to the job.
public static class FileScans
{
    // Microsoft promises no scan time. After this the file counts as not scanned and opens with a warning.
    public static readonly TimeSpan GiveUpAfter = TimeSpan.FromMinutes(30);
    private const int AskedPerPage = 20;

    public const string StillChecking = "This file is still being checked for viruses. Please try again in a few minutes.";
    public const string VirusFound = "A virus was found in this file, so it can't be opened.";
    public const string NotChecked = "This file could not be checked for viruses (a password-protected file can't be). Open it only if you were expecting it: choose \"Open anyway\" beside it.";

    public static FileScanStatus AtUpload(IBlobStorageService blob) => blob.ScansFiles ? FileScanStatus.Pending : FileScanStatus.NotAsked;

    public static FileScanStatus Decide(FileScanStatus stored, DateTime uploadedAt, FileScanAnswer answer, DateTime nowUtc) => answer switch
    {
        FileScanAnswer.Clean => FileScanStatus.Clean,
        FileScanAnswer.Malicious => FileScanStatus.Infected,
        FileScanAnswer.NotScanned => FileScanStatus.NotScanned,
        _ => stored == FileScanStatus.Pending && nowUtc - uploadedAt > GiveUpAfter ? FileScanStatus.NotScanned : stored
    };

    // What the file is now, saved when it changed. `file` carries the answer back for the page.
    public static async Task<FileScanStatus> NowAsync<T>(IPRODbContext db, IBlobStorageService blob, T file, DateTime nowUtc)
        where T : class, IScannedFile
    {
        if (file.ScanStatus is FileScanStatus.Clean or FileScanStatus.Infected) return file.ScanStatus;
        // Scanning switched off again: what was never answered opens as it did before there was a scanner.
        if (!blob.ScansFiles) return file.ScanStatus = FileScanStatus.NotAsked;

        var stored = file.ScanStatus;
        var now = Decide(stored, file.UploadedAt, await blob.ReadScanAsync(file.BlobUrl), nowUtc);
        var save = now == FileScanStatus.Infected ? FileScanStatus.Pending : now;   // the job records it and tells people
        if (save != stored)
        {
            DateTime? scannedAt = save == FileScanStatus.Pending ? null : nowUtc;
            var id = file.Id;
            await db.Set<T>().Where(f => f.Id == id && f.ScanStatus == stored)
                .ExecuteUpdateAsync(f => f.SetProperty(x => x.ScanStatus, save).SetProperty(x => x.ScannedAt, scannedAt));
        }
        return file.ScanStatus = now;
    }

    // A list about to be shown: the files still waiting are asked about, the newest first.
    public static async Task RefreshAsync<T>(IPRODbContext db, IBlobStorageService blob, IEnumerable<T> files) where T : class, IScannedFile
    {
        foreach (var file in files.Where(f => f.ScanStatus == FileScanStatus.Pending).OrderByDescending(f => f.Id).Take(AskedPerPage).ToList())
            await NowAsync(db, blob, file, DateTime.UtcNow);
    }

    // Null when the file may be opened, otherwise the sentence for the person who asked. `anyway`: they read the
    // warning beside a file that could not be checked and chose to open it.
    public static async Task<string?> WhyNotAsync<T>(IPRODbContext db, IBlobStorageService blob, T file, bool anyway) where T : class, IScannedFile =>
        await NowAsync(db, blob, file, DateTime.UtcNow) switch
        {
            FileScanStatus.Pending => StillChecking,
            FileScanStatus.Infected => VirusFound,
            FileScanStatus.NotScanned when !anyway => NotChecked,
            _ => null
        };

    // A visitor of an adviser's website cannot judge a warning: checked and clean, or from before the scanner.
    public static async Task<bool> MayVisitorOpenAsync<T>(IPRODbContext db, IBlobStorageService blob, T file) where T : class, IScannedFile =>
        await NowAsync(db, blob, file, DateTime.UtcNow) is FileScanStatus.Clean or FileScanStatus.NotAsked;
}

// One listed file (Views/Shared/_FileLink.cshtml): its label when there is something to say, its link when it may be
// opened. The lists put the label under the file's name and the link with the other buttons.
public sealed record FileLink(string Url, string Name, FileScanStatus Status, string Css = "btn btn-sm btn-outline-secondary",
    bool ShowLabel = true, bool ShowLink = true);
