namespace IPRO.Entities;

public class PortalDocument : IScannedFile
{
    public int Id { get; set; }
    public int ClientId { get; set; }
    public bool UploadedByClient { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string BlobUrl { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long FileSizeBytes { get; set; }
    public DateTime UploadedAt { get; set; } = DateTime.UtcNow;
    public int? DocumentRequestItemId { get; set; }   // 660: the item of a document request this file answers
    public FileScanStatus ScanStatus { get; set; }   // 767
    public DateTime? ScannedAt { get; set; }

    public Client Client { get; set; } = null!;
}
