param([switch]$Test)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms,System.Drawing
Add-Type -Path (Join-Path $PSScriptRoot 'PhaseShift.cs') -ReferencedAssemblies System.Windows.Forms,System.Drawing,System
if ($Test) {
    [PhaseShift]::Check()
} else {
    if ([int](Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion').CurrentBuildNumber -lt 19041) {
        throw 'PhaseShift requires Windows 10 version 2004 or newer.'
    }
    [PhaseShift]::Run()
}
