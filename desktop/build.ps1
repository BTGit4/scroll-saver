# Builds ScrollSaver.exe with the C# compiler that ships with Windows. Nothing to install.
$ErrorActionPreference = 'Stop'
$fw   = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
$meta = 'C:\Windows\System32\WinMetadata'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$out  = Join-Path (Split-Path -Parent $here) 'ScrollSaver.exe'

$refs = @(
  "$fw\System.dll", "$fw\System.Core.dll", "$fw\System.Drawing.dll", "$fw\System.Windows.Forms.dll",
  "$fw\WPF\UIAutomationClient.dll", "$fw\WPF\UIAutomationTypes.dll", "$fw\WPF\WindowsBase.dll",
  "$fw\System.Runtime.dll", "$fw\System.Runtime.WindowsRuntime.dll",
  "$meta\Windows.Foundation.winmd", "$meta\Windows.Media.winmd", "$meta\Windows.Graphics.winmd",
  "$meta\Windows.Storage.winmd", "$meta\Windows.Globalization.winmd"
) | ForEach-Object { "/r:$_" }

& "$fw\csc.exe" /nologo /target:winexe /optimize+ /platform:anycpu "/out:$out" $refs (Join-Path $here 'ScrollSaver.cs')
if ($LASTEXITCODE -ne 0) { throw "Build failed" }
"Built $out ($([math]::Round((Get-Item $out).Length / 1KB)) KB)"
