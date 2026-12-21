from pathlib import Path
import xml.etree.ElementTree as E
out=Path('docs/reporting/layout-candidates');out.mkdir(parents=True,exist_ok=True)
for code in ['SA_INVOICE','PO_ORDER']:
 refs=[0]
 def attrs(**kw):
  n=refs[0];refs[0]+=1;return {'Ref':str(n),**{k:str(v) for k,v in kw.items()}}
 root=E.Element('XtraReportsLayoutSerializer',attrs(SerializerVersion='26.1.4.0',ControlType='DevExpress.XtraReports.UI.XtraReport, DevExpress.XtraReports.v26.1, Version=26.1.4.0, Culture=neutral, PublicKeyToken=b88d1754d700e49a',DisplayName=code+' A4 design candidate',Margins='50, 50, 50, 50',PageWidthF=827,PageHeightF=1169,Version='26.1'))
 bands=E.SubElement(root,'Bands')
 def band(kind,height):
  b=E.SubElement(bands,'Item'+str(len(bands)+1),attrs(ControlType=kind,HeightF=height));return E.SubElement(b,'Controls')
 def label(parent,x,y,w,text=None,field=None,fmt=None,h=20):
  a=attrs(ControlType='XRLabel',SizeF=f'{w},{h}',LocationFloat=f'{x},{y}')
  if text is not None:a['Text']=text
  if fmt:a['TextFormatString']=fmt
  l=E.SubElement(parent,'Item'+str(len(parent)+1),a)
  if field:
   bs=E.SubElement(l,'ExpressionBindings');E.SubElement(bs,'Item1',attrs(EventName='BeforePrint',PropertyName='Text',Expression='['+field+']'))
  return l
 hdr=band('ReportHeaderBand',240)
 for y,f in [(0,'CompanyName'),(22,'CompanyLegalName'),(44,'CompanyAddress1'),(66,'CompanyAddress2')]:label(hdr,0,y,727,field='Header_'+f)
 label(hdr,0,96,350,text='BILL TO' if code=='SA_INVOICE' else 'SUPPLIER');label(hdr,377,96,350,text='DELIVER TO')
 for y,lf,rf in [(118,'BillingName','ShipName'),(140,'BillingAddress1','ShipAddress1'),(162,'BillingAddress2','ShipAddress2')]:
  label(hdr,0,y,350,field='Header_'+('PartyName' if code=='PO_ORDER' and lf=='BillingName' else lf));label(hdr,377,y,350,field='Header_'+rf)
 label(hdr,0,194,120,text='Document date');label(hdr,122,194,190,field='Header_DocumentDate',fmt='{0:yyyy-MM-dd}')
 label(hdr,377,194,100,text='Reference');label(hdr,479,194,248,field='Header_ExternalReference')
 label(hdr,0,216,120,text='Payment terms');label(hdr,122,216,190,field='Header_PaymentTerm');label(hdr,377,216,100,text='Currency');label(hdr,479,216,248,field='Header_Currency')
 columns=band('PageHeaderBand',26)
 for x,w,t in [(0,42,'No.'),(42,210,'Item'),(252,65,'UOM'),(317,100,'Quantity'),(417,150,'Unit price'),(567,160,'Net amount')]:label(columns,x,0,w,text=t,h=24)
 detail=band('DetailBand',68)
 for x,w,f,fmt in [(0,42,'LineNumber',None),(42,210,'ItemCode',None),(252,65,'DocumentUom',None),(317,100,'Quantity','{0:0.####}'),(417,150,'UnitPrice','{0:0.0000}'),(567,160,'NetAmount','{0:0.00}')]:label(detail,x,0,w,field=f,fmt=fmt,h=24)
 label(detail,42,26,685,field='Description',h=40)
 # Totals remain server-owned and are appended once after this acknowledgement block.
 footer=band('ReportFooterBand',100)
 label(footer,0,8,350,text='Prepared by: ____________________',h=24);label(footer,377,8,350,text='Acknowledged by: ____________________',h=24)
 label(footer,0,42,727,text='Unsigned acknowledgement only. Copy classification is shown above.',h=38)
 E.indent(root);E.ElementTree(root).write(out/(code+'.A4.candidate.repx'),encoding='utf-8',xml_declaration=True)
 print(code,'nodes',sum(1 for x in root.iter()))

# Profile2 is selected explicitly by the validator, never inferred by runtime.
for code in ['SA_INVOICE','PO_ORDER']:
 root=E.parse(out/(code+'.A4.candidate.repx')).getroot();root.set('ProfileVersion','2')
 for control in root.iter():
  if control.get('ControlType')!='XRLabel':continue
  control.set('FontSize','10')
  if control.get('Text') is not None:control.set('Bold','true')
  expression=control.find('./ExpressionBindings/Item1')
  field=expression.get('Expression','') if expression is not None else ''
  if field in ['[Quantity]','[UnitPrice]','[NetAmount]']:control.set('Alignment','Right')
  if field=='[Header_CompanyName]':control.set('FontSize','12');control.set('Bold','true')
 header=root.find('./Bands/Item1/Controls')
 refs[0]=max(int(x.get('Ref')) for x in root.iter() if x.get('Ref') is not None)+1
 for control in header:
  expression=control.find('./ExpressionBindings/Item1')
  field=expression.get('Expression','') if expression is not None else ''
  if field in ['[Header_CompanyName]','[Header_CompanyLegalName]','[Header_CompanyAddress1]','[Header_CompanyAddress2]']:
   control.set('SizeF','350,20')
 label(header,377,0,350,text='Registration / Contact')
 for y,f in [(22,'CompanyRegistrationNo'),(44,'CompanyPhone'),(66,'CompanyEmail')]:label(header,377,y,350,field='Header_'+f)
 E.indent(root);E.ElementTree(root).write(out/(code+'.A4.profile2.candidate.repx'),encoding='utf-8',xml_declaration=True)
