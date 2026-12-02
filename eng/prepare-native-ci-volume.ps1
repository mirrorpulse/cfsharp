[CmdletBinding()]
param([switch] $Cleanup)

$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'Windows') {
    throw 'Native test volume management requires a disposable Windows GitHub-hosted runner.'
}

if ($Cleanup) {
    $imagePath = $env:CFSHARP_NATIVE_TEST_IMAGE
    if (!$imagePath) { return }
    if ($imagePath -notmatch '^D:\\cfsharp-native-[0-9a-f]{32}\.vhd$') {
        throw 'The native test image path does not match the disposable VHD name.'
    }
    if (Test-Path -LiteralPath $imagePath -PathType Leaf) {
        if ((Get-DiskImage -ImagePath $imagePath -ErrorAction SilentlyContinue).Attached) {
            Dismount-DiskImage -ImagePath $imagePath
        }
        Remove-Item -LiteralPath $imagePath
    }
    return
}

$name = 'cfsharp-native-' + [Guid]::NewGuid().ToString('N')
$imagePath = Join-Path 'D:\' "$name.vhd"
$diskpartScript = Join-Path $env:RUNNER_TEMP "$name.txt"
"CFSHARP_NATIVE_TEST_IMAGE=$imagePath" >> $env:GITHUB_ENV

# Only create the new image with DiskPart. The Storage cmdlets identify the disk
# through the attached image and carry that selection through formatting.
try {
    "create vdisk file=`"$imagePath`" maximum=8192 type=expandable" | Set-Content -LiteralPath $diskpartScript -Encoding ascii
    & diskpart.exe /s $diskpartScript
    if ($LASTEXITCODE -ne 0) { throw 'DiskPart could not create the disposable native test VHD.' }
} finally {
    if (Test-Path -LiteralPath $diskpartScript) { Remove-Item -LiteralPath $diskpartScript }
}

$disks = @(Mount-DiskImage -ImagePath $imagePath -Access ReadWrite -PassThru | Get-Disk)
if ($disks.Count -ne 1 -or $disks[0].PartitionStyle -ne 'RAW' -or $disks[0].IsBoot -or $disks[0].IsSystem) {
    throw 'The disposable image must resolve to a single uninitialized non-system disk.'
}
$partition = $disks[0] | Initialize-Disk -PartitionStyle GPT -PassThru |
    New-Partition -AssignDriveLetter -UseMaximumSize
if ($partition.DriveLetter -notmatch '^[E-Z]$') {
    throw 'The disposable partition requires a drive letter separate from the runner volumes.'
}
Format-Volume -Partition $partition -FileSystem NTFS -NewFileSystemLabel 'CfSharp Native Tests' -Confirm:$false | Out-Null
$drive = "$($partition.DriveLetter):"
$root = Join-Path "$drive\" 'fixtures'
if ([IO.DriveInfo]::new($drive).DriveFormat -cne 'NTFS') {
    throw 'The mounted native test volume is not NTFS.'
}
& fsutil.exe usn createjournal m=33554432 a=4194304 $drive
if ($LASTEXITCODE -ne 0) { throw 'Could not enable the USN journal on the isolated NTFS test volume.' }
& fsutil.exe usn queryjournal $drive
if ($LASTEXITCODE -ne 0) { throw 'The isolated NTFS test volume has no usable USN journal.' }

$temp = Join-Path $root 'temp'
[void][IO.Directory]::CreateDirectory($temp)
@("CFSHARP_NATIVE_TEST_ROOT=$root", "CFSHARP_NATIVE_TEST_TEMP=$temp") >> $env:GITHUB_ENV
Write-Output "Native fixtures use $root (NTFS). The image is stored on D:."
