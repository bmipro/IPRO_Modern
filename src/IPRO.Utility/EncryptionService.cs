using System.Security.Cryptography;

namespace IPRO.Utility;

public static class EncryptionService
{
    public static string GenerateToken(int length = 32)
    {
        var bytes = new byte[length];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes).Replace("+", "-").Replace("/", "_").TrimEnd('=');
    }

    // 683 (audit 2026-11-26, U01-18): GenerateInvoiceNumber stood here with no caller (both invoice services number
    // their own) and drew five random digits a day against a unique index; removed so nothing new reuses it.
}
