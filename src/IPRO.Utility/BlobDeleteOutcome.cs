namespace IPRO.Utility;

// 683 (audit 2026-11-26, W02-18): DeleteAsync answers false both when the file was already gone and when
// storage failed or refused, so a screen could not tell "nothing left to remove" from "the file is still
// there". A screen that promises "deleted" asks for the outcome instead and keeps its row on Failed.
public enum BlobDeleteOutcome
{
    Deleted,
    AlreadyGone,
    Failed
}

// A storage service that can tell the three apart implements this. The real Azure service does; a
// test fake that does not keeps the old answer (see BlobDeletes.RemoveFileAsync).
public interface IBlobDeleteWithOutcome
{
    Task<BlobDeleteOutcome> DeleteWithOutcomeAsync(string blobUrl);
}

public static class BlobDeletes
{
    // The outcome where the service can give it; otherwise DeleteAsync's true/false read the old way
    // (false = already gone), so services and fakes without the outcome behave exactly as before.
    public static async Task<BlobDeleteOutcome> RemoveFileAsync(this IBlobStorageService blob, string blobUrl)
    {
        if (blob is IBlobDeleteWithOutcome withOutcome) return await withOutcome.DeleteWithOutcomeAsync(blobUrl);
        return await blob.DeleteAsync(blobUrl) ? BlobDeleteOutcome.Deleted : BlobDeleteOutcome.AlreadyGone;
    }
}
