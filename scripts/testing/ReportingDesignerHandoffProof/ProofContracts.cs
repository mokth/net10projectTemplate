using System.Xml;
using ReportingDesignerHostProof;

namespace ReportingDesignerHandoffProof;

// Synthetic protocol vocabulary only. These are not ERP authorization, layout
// storage, publication, or native candidate types. The current trusted seed
// importer accepts the reviewed 26.1.3 XML profile, not arbitrary native output.
internal sealed record ProofReportScope(string Kind, string Company, string? BranchCode)
{
    internal static ProofReportScope Branch(string company, string branch) => new("B", company, branch);
    internal static ProofReportScope CompanyWide(string company) => new("C", company, null);
}
internal sealed record ProofReportActor(int Uid, ProofReportScope Scope);
internal sealed class ProofRejectedException(string message) : Exception(message);
internal sealed class ProofConflictException() : Exception("Synthetic draft conflict");

internal static class ProofReportCodes
{
    internal const string Invoice = PilotLayoutProfile.Invoice;
    internal const string PurchaseOrder = PilotLayoutProfile.PurchaseOrder;
    internal static void Validate(string target)
    {
        if (target is not (Invoice or PurchaseOrder)) throw new ProofRejectedException("Unknown synthetic target");
    }
}

internal static class ProofLayoutValidator
{
    internal const int MaximumBytes = PilotLayoutProfile.MaxBytes;
    internal static PilotLayout Parse(string target, byte[] bytes, string hash)
    {
        ProofReportCodes.Validate(target);
        if (bytes.Length is < 1 or > MaximumBytes || DesignerHandoff.Hash(bytes) != hash)
            throw new ProofRejectedException("Synthetic profile integrity failure");
        try { return PilotLayoutProfile.Import(target, bytes); }
        catch (Exception e) when (e is InvalidDataException or XmlException or InvalidOperationException)
        {
            throw new ProofRejectedException("Synthetic seed profile rejected");
        }
    }

    internal static byte[] ReadCurrentSeed(string target) => PilotLayoutProfile.ReadCurrentSeedBytes(target);
}
