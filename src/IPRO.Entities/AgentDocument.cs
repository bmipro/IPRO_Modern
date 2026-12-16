namespace IPRO.Entities;

public class AgentDocument : IScannedFile
{
    public int Id { get; set; }
    public int AgentUserId { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string BlobUrl { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long FileSizeBytes { get; set; }
    public string Category { get; set; } = string.Empty;
    public DateTime UploadedAt { get; set; } = DateTime.UtcNow;
    public FileScanStatus ScanStatus { get; set; }   // 767
    public DateTime? ScannedAt { get; set; }
}
