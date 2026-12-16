using System;

namespace IPRO.Entities;

// 767 (decision 70): what is known about viruses in a stored file. The scanner is Azure's own (Microsoft Defender for
// Storage): it reads each new file and writes its answer on the file; iPro copies the answer here.
public enum FileScanStatus
{
    NotAsked = 0,    // stored while scanning was off: opens as it always did
    Pending = 1,     // waiting for the scanner: nobody opens it
    Clean = 2,
    Infected = 3,    // nobody opens it; the file itself is never deleted by this
    NotScanned = 4   // the scanner could not read it (a password), or gave no answer in time: opens after a warning
}

// The two kinds of file iPro holds back until they are checked: a client's portal documents and an adviser's own.
public interface IScannedFile
{
    int Id { get; }
    string BlobUrl { get; }
    DateTime UploadedAt { get; }
    FileScanStatus ScanStatus { get; set; }
    DateTime? ScannedAt { get; set; }
}
