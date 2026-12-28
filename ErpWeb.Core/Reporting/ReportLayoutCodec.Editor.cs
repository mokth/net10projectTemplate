namespace ErpWeb.Core.Reporting;

public sealed record ReportLayoutEditorMetadata(
    IReadOnlySet<string> OriginalControls,
    IReadOnlyDictionary<string,string[]> CaptionChoices,
    IReadOnlySet<string> FreeCaptions,
    IReadOnlyList<string> AdditionalCompanyFields);

public static partial class ReportLayoutCodec
{
    /// <summary>Presentation hints for the inert editor; Validate remains the authority for every edit.</summary>
    public static ReportLayoutEditorMetadata DescribeEditor(ReportLayoutDocument layout)
    {
        var baseline=layout.Dynamic is null?Baseline(layout.Target):DynamicBaseline(layout.Target,layout.Dynamic);
        var controls=baseline.Bands.SelectMany(b=>b.Controls).ToArray();
        var choices=new Dictionary<string,string[]>(StringComparer.Ordinal);
        var free=new HashSet<string>(StringComparer.Ordinal);
        var aliases=new[]{"No.","Line","Item","Code","Product Code","Item Description","Product Description",
            "Unit","Unit of Measure","Net Amount","Line Net","Net (Excl. Tax)"};
        foreach(var original in controls.Where(c=>c.Field is null&&c.Kind=="XRLabel"&&EditableCaption(c.Name)))
        {
            if(original.Name is "lblSigLeft" or "lblSigRight") { free.Add(original.Name);continue; }
            var allowed=aliases.Prepend(original.Text??"").Distinct(StringComparer.Ordinal)
                .Where(text=>text==original.Text||CaptionAllowed(original with{Text=text},original)).ToArray();
            if(allowed.Length>1) choices[original.Name]=allowed;
        }
        return new(controls.Select(c=>c.Name).ToHashSet(StringComparer.Ordinal),choices,free,
            layout.Dynamic is null?OptionalFields.ToArray():[]);
    }
}
