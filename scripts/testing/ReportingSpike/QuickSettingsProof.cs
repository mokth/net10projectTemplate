using System.Collections.Immutable;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using DevExpress.XtraReports.UI;

namespace ReportingSpike;

// Isolated feasibility proof; these types are not production report services.
internal static class QuickSettingsProof
{
    private const string Standard = """{"schema":1,"orientation":"portrait","margin":50,"columns":["item","quantity","unitPrice","netAmount"]}""";
    private const int MaxLines = 2000, MaxPages = 120, MaxBytes = 8 * 1024 * 1024;
    private enum Field { Item, Quantity, UnitPrice, NetAmount }
    private sealed record Layout(bool Landscape,int Margin,ImmutableArray<Field> Columns);
    private static readonly Dictionary<string,Field> Fields=new(StringComparer.Ordinal){["item"]=Field.Item,["quantity"]=Field.Quantity,["unitPrice"]=Field.UnitPrice,["netAmount"]=Field.NetAmount};
    private sealed class Rejected(string message):Exception(message);
    private sealed record Output(byte[] Pdf,int Pages,long Milliseconds);

    public static async Task RunAsync()
    {
        var standard=Parse(Encoding.UTF8.GetBytes(Standard));
        var rearranged=Parse(Encoding.UTF8.GetBytes("""{"columns":["quantity","item","netAmount","unitPrice"],"margin":60,"orientation":"landscape","schema":1}"""));
        var reordered=Parse(Encoding.UTF8.GetBytes("""{"columns":["item","quantity","unitPrice","netAmount"],"margin":50,"orientation":"portrait","schema":1}"""));
        Check(Canonical(standard).SequenceEqual(Canonical(reordered)),"Typed quick settings canonical serialization independent of JSON property order");
        Check(rearranged.Landscape && rearranged.Margin==60 && rearranged.Columns[0]==Field.Quantity,"Typed orientation, margin and column order allowed");
        foreach(var (name,json) in new (string,string)[]{
            ("REPX/XML", "<XtraReport/>") ,("type activation",Standard.Replace("\"schema\":1","\"$type\":\"System.Type\",\"schema\":1")),
            ("arbitrary SQL",Standard.Replace("\"schema\":1","\"sql\":\"SELECT 1\",\"schema\":1")),
            ("remote image",Standard.Replace("\"schema\":1","\"imageUrl\":\"https://example.invalid/logo.png\",\"schema\":1")),
            ("file image",Standard.Replace("\"schema\":1","\"imagePath\":\"C:/secret\",\"schema\":1")),
            ("script",Standard.Replace("\"schema\":1","\"script\":\"run()\",\"schema\":1")),
            ("arbitrary expression",Standard.Replace("\"unitPrice\"","\"[PrivateCost]\"")),
            ("cross-report field",Standard.Replace("\"unitPrice\"","\"VendorBankAccount\"")),
            ("missing amount",Standard.Replace(",\"netAmount\"","")),
            ("duplicate field",Standard.Replace("\"netAmount\"","\"unitPrice\"")),
            ("duplicate property",Standard.Replace("\"schema\":1","\"schema\":1,\"schema\":1")),
            ("unknown version",Standard.Replace("\"schema\":1","\"schema\":2")),
            ("wrong JSON type",Standard.Replace("\"schema\":1","\"schema\":\"1\"")),
            ("invalid margin",Standard.Replace("\"margin\":50","\"margin\":999")),
            ("invalid orientation",Standard.Replace("portrait","other")),
            ("oversized settings",Standard+new string(' ',16384)),
            ("deep object", "{\"schema\":"+new string('[',20)+"1"+new string(']',20)+"}")})
            Reject(()=>Parse(Encoding.UTF8.GetBytes(json)),"Hostile or invalid settings rejected before engine: "+name);

        var gate=new Admission(2,4);
        using (var a=gate.Acquire("subject-A"))
        using (var b=gate.Acquire("subject-A"))
        using (var c=gate.Acquire("subject-B"))
        using (var d=gate.Acquire("subject-C"))
        {
            Reject(()=>gate.Acquire("subject-A"),"Per-subject render cap across sessions");
            Reject(()=>gate.Acquire("subject-D"),"Global render cap rejects without unbounded queue");
        }
        using(gate.Acquire("subject-A")) Check(true,"Quota leases released and reusable");
        var concurrent=Enumerable.Range(0,8).Select(_=>Task.Run(()=>{try{return gate.Acquire("single-subject");}catch(Rejected){return null;}})).ToArray();
        var leases=await Task.WhenAll(concurrent);
        Check(leases.Count(x=>x is not null)==2,"Actual concurrent admission permits exactly two for same subject");
        foreach(var lease in leases)lease?.Dispose();

        // Arbitrary consistent synthetic source totals; never calculated by the renderer.
        static SpikeInvoice Data(int count)=>new("INV-DEMO-001","SYNTHETIC A",count*21.20m,Enumerable.Range(0,count).Select(i=>new SpikeLine($"DEMO-{i+1:0000}",2m,10m,20m)).ToArray());
        await RejectAsync(()=>RenderAsync(gate,"subject-A",Data(MaxLines+1),standard),"Oversized document rejected before engine, no truncation");
        await RejectAsync(()=>RenderAsync(gate,"subject-A",Data(1) with{Customer=new string('X',129)},standard),"Oversized text rejected before engine, no truncation");
        var one=await RenderAsync(gate,"subject-A",Data(1),standard);
        Check(one.Pages==1 && one.Pdf.AsSpan(0,5).SequenceEqual("%PDF-"u8),"Actual DevExpress 26.1.4 renders allowed typed layout");
        var multi=await RenderAsync(gate,"subject-A",Data(200),rearranged);
        Check(multi.Pages>1 && multi.Pages<=MaxPages,"Actual multi-page landscape layout renders within page cap");
        await RejectAsync(()=>RenderAsync(gate,"subject-A",Data(200),standard,maxPages:1),"Oversized page count fails before PDF release");
        // Real PDF engine writes through the capped stream; no result can escape on failure.
        await RejectAsync(()=>RenderAsync(gate,"subject-A",Data(1),standard,maxBytes:512),"Actual export exceeding byte cap rejected during output write");
        using(var cancel=new CancellationTokenSource())
        {
            cancel.Cancel();
            await Cancelled(()=>RenderAsync(gate,"subject-A",Data(1),standard,external:cancel.Token),"Pre-cancelled job releases no document");
        }
        using(var cancel=new CancellationTokenSource())
            await Cancelled(()=>RenderAsync(gate,"subject-A",Data(200),standard,external:cancel.Token,proofDuringRender:cancel.Cancel),"Cancellation requested inside actual rendering prevents result release");
        var max=await RenderAsync(gate,"subject-A",Data(MaxLines),standard);
        Check(max.Pages<=MaxPages && max.Pdf.Length<=MaxBytes,"Actual 2,000-line boundary completes without truncation under proposed page/PDF caps");
        Console.WriteLine($"MEASURED: 200 lines {multi.Pages} pages, {multi.Pdf.Length} bytes, {multi.Milliseconds} ms; 2,000 lines {max.Pages} pages, {max.Pdf.Length} bytes, {max.Milliseconds} ms.");
        File.WriteAllBytes(Path.Combine(AppContext.BaseDirectory,"quicksettings-proof.pdf"),multi.Pdf);
        File.WriteAllBytes(Path.Combine(AppContext.BaseDirectory,"quicksettings-max-proof.pdf"),max.Pdf);
        Console.WriteLine("PASS: typed-settings and bounded app-controlled synthetic PDF proof (not native viewer circuit quotas, ERP data or production authorization).");
    }

    private static Layout Parse(byte[] bytes)
    {
        if(bytes.Length is <1 or >16384)throw new Rejected("Settings size");
        try
        {
            using var json=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=5,AllowTrailingCommas=false,CommentHandling=JsonCommentHandling.Disallow});
            if(json.RootElement.ValueKind!=JsonValueKind.Object)throw new Rejected("Expected settings object");
            var props=new Dictionary<string,JsonElement>(StringComparer.Ordinal);
            foreach(var prop in json.RootElement.EnumerateObject())
                if(prop.Name is not ("schema" or "orientation" or "margin" or "columns") || !props.TryAdd(prop.Name,prop.Value))throw new Rejected("Unknown or duplicate property");
            if(props.Count!=4 || props["schema"].ValueKind!=JsonValueKind.Number || props["schema"].GetInt32()!=1)throw new Rejected("Schema");
            var orientation=props["orientation"].GetString();
            if(orientation is not("portrait" or "landscape"))throw new Rejected("Orientation");
            int margin=props["margin"].GetInt32();
            if(margin is <40 or >75)throw new Rejected("Margin");
            if(props["columns"].ValueKind!=JsonValueKind.Array || props["columns"].GetArrayLength()!=4)throw new Rejected("Four mandatory columns");
            var columns=ImmutableArray.CreateBuilder<Field>();
            foreach(var column in props["columns"].EnumerateArray())
                if(column.GetString() is not { } name || !Fields.TryGetValue(name,out var field) || columns.Contains(field))throw new Rejected("Field not allowed or repeated");else columns.Add(field);
            return new(orientation=="landscape",margin,columns.ToImmutable());
        }
        catch(Exception ex) when(ex is JsonException or InvalidOperationException or FormatException or OverflowException)
        {throw new Rejected("Invalid settings encoding, type or shape");}
    }
    private static byte[] Canonical(Layout layout)=>JsonSerializer.SerializeToUtf8Bytes(new{schema=1,orientation=layout.Landscape?"landscape":"portrait",margin=layout.Margin,columns=layout.Columns.Select(field=>Fields.Single(x=>x.Value==field).Key).ToArray()});

    private static async Task<Output> RenderAsync(Admission gate,string subject,SpikeInvoice data,Layout layout,int maxPages=MaxPages,int maxBytes=MaxBytes,CancellationToken external=default,Action? proofDuringRender=null)
    {
        using var lease=gate.Acquire(subject);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(external);
        deadline.CancelAfter(TimeSpan.FromSeconds(60)); var token=deadline.Token;
        token.ThrowIfCancellationRequested();
        if(data.Lines.Count is <1 or >MaxLines || data.Number.Length>40 || data.Customer.Length>128 || data.Lines.Any(l=>l.ItemCode.Length>32))throw new Rejected("Source limit; do not truncate");
        var watch=Stopwatch.StartNew();
        using var report=Build(data,layout);
        if(proofDuringRender is not null)report.BeforePrint+=(_,_)=>proofDuringRender();
        await report.CreateDocumentAsync(token);
        token.ThrowIfCancellationRequested();
        int pages=report.Pages.Count;
        if(pages<1||pages>maxPages)throw new Rejected("Page limit");
        using var pdf=new LimitedStream(maxBytes);
        try {await report.ExportToPdfAsync(pdf,null,token);}
        catch(Exception ex) when(pdf.Overflowed && ex is not OperationCanceledException){throw new Rejected("PDF byte limit");}
        token.ThrowIfCancellationRequested();
        if(pdf.Overflowed||pdf.Length<5||pdf.Length>maxBytes)throw new Rejected("PDF byte limit");
        return new(pdf.Bytes(),pages,watch.ElapsedMilliseconds);
    }

    private static XtraReport Build(SpikeInvoice data,Layout layout)
    {
        var report=new XtraReport{Landscape=layout.Landscape,Margins=new DevExpress.Drawing.DXMargins(layout.Margin,layout.Margin,layout.Margin,layout.Margin),DataSource=data.Lines.ToArray(),DisplayName="Synthetic typed-settings proof"};
        float width=report.PageWidth-report.Margins.Left-report.Margins.Right;
        var heading=new ReportHeaderBand{HeightF=24};
        heading.Controls.Add(Label($"Customer: {data.Customer}",0,0,width,22));
        // Classification and document identity are trusted and repeated on EVERY page.
        var columns=new PageHeaderBand{HeightF=48};var detail=new DetailBand{HeightF=24};
        columns.Controls.Add(Label($"DRAFT - SYNTHETIC PROOF | Invoice: {data.Number}",0,0,width,22));
        float x=0;foreach(var field in layout.Columns)
        {
            var (title,property,format,fraction)=field switch{
                Field.Item=>("Item",nameof(SpikeLine.ItemCode),(string?)null,.40f),
                Field.Quantity=>("Quantity",nameof(SpikeLine.Quantity),"{0:0.####}",.20f),
                Field.UnitPrice=>("Unit price",nameof(SpikeLine.UnitPrice),"{0:0.00}",.20f),
                Field.NetAmount=>("Net amount",nameof(SpikeLine.NetAmount),"{0:0.00}",.20f),
                _=>throw new Rejected("Unknown field")};
            float w=width*fraction;
            columns.Controls.Add(Label(title,x,24,w,22));
            var label=Label("",x,0,w,22);label.ExpressionBindings.Add(new ExpressionBinding("BeforePrint","Text",$"[{property}]"));
            if(format is not null)label.TextFormatString=format;
            detail.Controls.Add(label);x+=w;
        }
        var footer=new ReportFooterBand{HeightF=28};footer.Controls.Add(Label($"Provided total: {data.Total:0.00} MYR",0,0,width,25));
        report.Bands.AddRange(new Band[]{heading,columns,detail,footer});return report;
    }
    private static XRLabel Label(string text,float x,float y,float width,float height)=>new(){Text=text,BoundsF=new System.Drawing.RectangleF(x,y,width,height)};
    private static void Check(bool ok,string text){if(!ok)throw new InvalidOperationException("FAIL: "+text);Console.WriteLine("PASS: "+text);}
    private static void Reject(Action action,string text){try{action();}catch(Rejected){Check(true,text);return;}Check(false,text);}
    private static async Task RejectAsync(Func<Task<Output>> action,string text){try{await action();}catch(Rejected){Check(true,text);return;}Check(false,text);}
    private static async Task Cancelled(Func<Task<Output>> action,string text){try{await action();}catch(OperationCanceledException){Check(true,text);return;}Check(false,text);}

    private sealed class Admission(int perSubject,int global)
    {
        private readonly object _gate=new();private readonly Dictionary<string,int> _active=new();private int _total;
        public IDisposable Acquire(string subject){lock(_gate){int n=_active.GetValueOrDefault(subject);if(n>=perSubject||_total>=global)throw new Rejected("Capacity");_active[subject]=n+1;_total++;return new Lease(this,subject);}}
        private void Release(string subject){lock(_gate){if(--_active[subject]==0)_active.Remove(subject);_total--;}}
        private sealed class Lease(Admission owner,string subject):IDisposable{private Admission? _owner=owner;public void Dispose()=>Interlocked.Exchange(ref _owner,null)?.Release(subject);}
    }
    private sealed class LimitedStream(int limit):Stream
    {
        private readonly MemoryStream _inner=new();public bool Overflowed{get;private set;}
        private void Bound(long length){if(length<0||length>limit){Overflowed=true;throw new Rejected("PDF byte limit");}}
        public byte[] Bytes()=>_inner.ToArray();public override bool CanRead=>true;public override bool CanSeek=>true;public override bool CanWrite=>true;public override long Length=>_inner.Length;
        public override long Position{get=>_inner.Position;set{Bound(value);_inner.Position=value;}}
        public override void Flush()=>_inner.Flush();public override int Read(byte[] buffer,int offset,int count)=>_inner.Read(buffer,offset,count);
        public override long Seek(long offset,SeekOrigin origin){long target=checked(offset+(origin switch{SeekOrigin.Begin=>0,SeekOrigin.Current=>Position,SeekOrigin.End=>Length,_=>throw new ArgumentOutOfRangeException(nameof(origin))}));Bound(target);return _inner.Seek(offset,origin);}
        public override void SetLength(long value){Bound(value);_inner.SetLength(value);}
        public override void Write(byte[] buffer,int offset,int count){Bound(checked(Position+count));_inner.Write(buffer,offset,count);}
        public override void Write(ReadOnlySpan<byte> buffer){Bound(checked(Position+buffer.Length));_inner.Write(buffer);}
        public override void WriteByte(byte value){Bound(checked(Position+1));_inner.WriteByte(value);}
        public override Task WriteAsync(byte[] buffer,int offset,int count,CancellationToken token){token.ThrowIfCancellationRequested();Write(buffer,offset,count);return Task.CompletedTask;}
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,CancellationToken token=default){token.ThrowIfCancellationRequested();Write(buffer.Span);return ValueTask.CompletedTask;}
        protected override void Dispose(bool disposing){if(disposing)_inner.Dispose();base.Dispose(disposing);}
    }
}
