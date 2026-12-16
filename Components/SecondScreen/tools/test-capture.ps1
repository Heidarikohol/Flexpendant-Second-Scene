param([string]$Dll, [string]$Out, [string]$Title = "FlexPendant")
# Runs the component's CaptureWorker outside RobotStudio and saves one frame as PNG (read-only test).
Add-Type -AssemblyName System.Drawing
$asm = [Reflection.Assembly]::LoadFrom($Dll)
$t = $asm.GetType('SecondScreen.CaptureWorker')
$h = $t.GetMethod('FindFlexPendantWindow', [Type[]]@([string])).Invoke($null, @($Title))
"window handle: $h"
if ($h -eq [IntPtr]::Zero) { "no window found"; return }
$w = [Activator]::CreateInstance($t, $true)
$t.GetField('WindowTitle').SetValue($w, $Title)
$take = $t.GetMethod('TakeLatest')
$deadline = (Get-Date).AddSeconds(8); $f = $null
while (-not $f -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 200; $f = $take.Invoke($w, $null) }
"status: " + $t.GetField('Status').GetValue($w)
if ($f) {
  $ft = $f.GetType()
  $ft.GetField('Image').GetValue($f).Save($Out, [System.Drawing.Imaging.ImageFormat]::Png)
  "content on screen: " + $ft.GetField('ContentOnScreen').GetValue($f)
  "content in image:  " + $ft.GetField('ContentInImage').GetValue($f)
  "saved: $Out"
}
$t.GetMethod('Dispose').Invoke($w, $null)
