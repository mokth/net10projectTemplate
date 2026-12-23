using System.Text.Json;
using System.Text.RegularExpressions;

namespace ErpWeb.Reporting;

internal static class ReportingPrintPage
{
    private static readonly Regex SafeFileNameRegex = new(@"^[A-Za-z0-9._-]{1,80}\.pdf$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal static string Create(byte[] pdf, string downloadFileName, string title, string nonce, string pathBase = "")
    {
        var safeFileName = SafeFileNameRegex.IsMatch(downloadFileName) ? downloadFileName : "document.pdf";
        var encodedTitle = System.Net.WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(title) ? "Print Document" : title);
        var normalizedBase = string.IsNullOrWhiteSpace(pathBase) ? string.Empty : pathBase.TrimEnd('/');

        return $$$"""
<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>{{{encodedTitle}}}</title>
<style nonce="{{{nonce}}}">
body{margin:0;font:16px system-ui,-apple-system,Segoe UI,sans-serif;background:#f4f5f7;color:#202124}
header{position:sticky;top:0;z-index:10;padding:14px 18px;background:#fff;border-bottom:1px solid #d9dee7}
nav{display:flex;gap:10px;flex-wrap:wrap;align-items:center}
a,button{font:inherit;font-size:14px;font-weight:600;padding:8px 14px;border:1px solid #c2cad6;border-radius:6px;background:#fff;color:#164b91;text-decoration:none;cursor:pointer}
button.primary{background:#164b91;color:#fff;border-color:#164b91}
button:disabled{opacity:.55;cursor:not-allowed}
main{padding:16px}
.page{display:block;max-width:100%;height:auto;margin:0 auto 16px;background:#fff;box-shadow:0 2px 10px rgba(0,0,0,.1)}
p{margin:10px 0 0;font-size:13px;color:#526071}
@media print{header{display:none}main{padding:0}.page{width:100%;margin:0;box-shadow:none;break-after:page}.page:last-child{break-after:auto}}
</style>
</head>
<body>
<header>
  <nav aria-label="PDF actions">
    <button id="print" class="primary" type="button" disabled>Print</button>
    <a id="open" target="_blank" rel="noopener noreferrer">Open PDF</a>
    <a id="download" download="{{{safeFileName}}}">Download PDF</a>
  </nav>
  <p id="status" role="status">Loading PDF preview. You can download the complete PDF at any time.</p>
</header>
<main id="preview" aria-label="Document pages"></main>
<script type="module" nonce="{{{nonce}}}">
const bytes=Uint8Array.from(atob('{{{Convert.ToBase64String(pdf)}}}'),c=>c.charCodeAt(0));
const url=URL.createObjectURL(new Blob([bytes],{type:'application/pdf'}));
document.getElementById('open').href=url;
document.getElementById('download').href=url;
document.getElementById('print').onclick=()=>window.print();
try {
  const pdfjs=await import({{{JsonSerializer.Serialize(normalizedBase + "/lib/pdfjs/6.5.438/pdf.min.mjs")}}});
  pdfjs.GlobalWorkerOptions.workerSrc={{{JsonSerializer.Serialize(normalizedBase + "/lib/pdfjs/6.5.438/pdf.worker.min.mjs")}}};
  pdfjs.GlobalWorkerOptions.rendererSrc={{{JsonSerializer.Serialize(normalizedBase + "/lib/pdfjs/6.5.438/pdf.renderer.min.mjs")}}};
  const documentPdf=await pdfjs.getDocument({data:bytes,isEvalSupported:false,enableXfa:false}).promise;
  if(documentPdf.numPages>120)throw new Error('Page limit');
  let pixels=0;
  for(let number=1;number<=documentPdf.numPages;number++){
    const page=await documentPdf.getPage(number);
    const viewport=page.getViewport({scale:1.5});
    const width=Math.ceil(viewport.width),height=Math.ceil(viewport.height);
    pixels+=width*height;
    if(width*height>3000000||pixels>24000000)throw new Error('Preview size limit');
    const canvas=document.createElement('canvas');canvas.width=width;canvas.height=height;
    await page.render({canvasContext:canvas.getContext('2d'),viewport}).promise;
    const image=new Image();image.className='page';image.alt='Document page '+number+' of '+documentPdf.numPages;
    image.src=canvas.toDataURL('image/png');await image.decode();
    document.getElementById('preview').append(image);canvas.width=canvas.height=0;page.cleanup();
  }
  document.getElementById('status').textContent=documentPdf.numPages+' page(s) ready.';
  document.getElementById('print').disabled=false;
  try { void Promise.resolve(documentPdf.destroy()).catch(()=>{}); } catch {}
} catch {
  document.getElementById('print').disabled=true;
  document.getElementById('preview').replaceChildren();
  document.getElementById('status').textContent='Inline preview unavailable. Use Download PDF or Open PDF to print.';
}
</script>
</body>
</html>
""";
    }
}
