Add-Type -AssemblyName System.Drawing
$destination=Join-Path $PSScriptRoot '..\Printly\Assets'
$frames=@()
foreach($size in @(16,24,32,48,64,128,256)) {
 $b=[System.Drawing.Bitmap]::new($size,$size); $g=[System.Drawing.Graphics]::FromImage($b); $g.SmoothingMode='AntiAlias'; $g.ScaleTransform($size/256.0,$size/256.0)
 $bg=[System.Drawing.SolidBrush]::new([System.Drawing.ColorTranslator]::FromHtml('#6257E8')); $white=[System.Drawing.SolidBrush]::new([System.Drawing.Color]::White); $mint=[System.Drawing.SolidBrush]::new([System.Drawing.ColorTranslator]::FromHtml('#65F0CC'))
 $g.FillEllipse($bg,0,0,256,256); $g.FillRectangle($white,78,55,100,51); $g.FillRectangle($white,49,94,158,86); $g.FillRectangle($bg,72,137,112,52); $g.FillRectangle($white,82,149,92,55); $g.FillEllipse($mint,171,110,13,13)
 $pen=[System.Drawing.Pen]::new($mint,9); $pen.StartCap='Round'; $pen.EndCap='Round'; $g.DrawArc($pen,171,25,55,55,210,90); $g.DrawArc($pen,181,35,35,35,210,90)
 $g.Dispose(); $m=[System.IO.MemoryStream]::new(); $b.Save($m,[System.Drawing.Imaging.ImageFormat]::Png); $frames+=,@{Size=$size;Bytes=$m.ToArray()}; if($size -eq 256){$b.Save((Join-Path $destination 'printly.png'),[System.Drawing.Imaging.ImageFormat]::Png)}; $b.Dispose();$m.Dispose()
}
$out=[System.IO.MemoryStream]::new();$w=[System.IO.BinaryWriter]::new($out);$w.Write([uint16]0);$w.Write([uint16]1);$w.Write([uint16]$frames.Count);$offset=6+16*$frames.Count
foreach($f in $frames){$n=if($f.Size -eq 256){0}else{$f.Size};$w.Write([byte]$n);$w.Write([byte]$n);$w.Write([uint16]0);$w.Write([uint16]1);$w.Write([uint16]32);$w.Write([uint32]$f.Bytes.Length);$w.Write([uint32]$offset);$offset+=$f.Bytes.Length}
foreach($f in $frames){$w.Write([byte[]]$f.Bytes)};[IO.File]::WriteAllBytes((Join-Path $destination 'printly.ico'),$out.ToArray());$w.Dispose();$out.Dispose()
