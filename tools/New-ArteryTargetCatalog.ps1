#Requires -Version 7.0
# 对照 arm.gnu 的 OpenOCD e5888bda3/src/flash/nor/artery.{c,h}、雅特力设备包及 AT32DB/device。
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$DriverSource,
    [Parameter(Mandatory)][string]$Packs,
    [Parameter(Mandatory)][string]$WorkbenchDevices,
    [Parameter(Mandatory)][string]$Output
)
$ErrorActionPreference = 'Stop'
$source = Join-Path $DriverSource 'artery.c'
if ((Get-FileHash $source).Hash -ne '93A653ABD331FEDF05D8AC4FADA82B61A6566A0AE4A9580650879FF790DDCF52' -or
    (Get-FileHash (Join-Path $DriverSource 'artery.h')).Hash -ne '3462CD1E5E24B578E1A3E18E10E4EE6000DFEB630B4C3948EB87A58F369C2DE9') {
    throw '驱动来源变化，需要重新核对调试地址、PID 与容量规则。'
}
$ids = @{}
foreach ($pack in Get-ChildItem $Packs -Directory -Filter 'artery.*') {
    $file = Join-Path $pack.FullName '0.1.1/payload/manifest.json'
    if (!(Test-Path $file)) { continue }
    $manifest = Get-Content $file -Raw | ConvertFrom-Json
    $chipHeaders = Get-ChildItem (Split-Path $file) -Filter 'at32*.h' -Recurse -File |
        Select-String '^\s*#define\s+__FPU_PRESENT\s+([01])U?\b'
    if (@($chipHeaders).Count -ne 1) { continue }
    $fpu = $chipHeaders.Matches.Groups[1].Value -eq '1'
    foreach ($device in $manifest.devices) {
        if ($device.cpuFlags -notcontains '-mcpu=cortex-m4' -or $device.flashOrigin -ne 0x08000000 -or
            $device.ramOrigin -ne 0x20000000 -or $device.toolsetId -ne 'arm.gnu') { continue }
        if ($ids.ContainsKey($device.id)) { throw "器件重复 $($device.id)" }
        $ids[$device.id] = @{Device=$device; Fpu=$fpu}
    }
}
$matchesById = [regex]::Matches((Get-Content $source -Raw),
    '\.pid = (0x[\da-fA-F]+),\s*\.name = "([A-Z0-9\-]+)",\s*\.series = ARTERY_SERIES_\w+,\s*\.flash_size = (\d+),\s*\.page_size = (\d+),')
if ($matchesById.Count -ne 108) { throw 'Flash 驱动条目不完整' }

# A423 与 F423 的闪存控制器、时钟寄存器、扇区大小和保护布局一致。
# 固定这两份已经按 RM 2.00/2.03 核对过的设备包头文件。仅支持 AT32DB 也明确给出同一 PID 的条目。
foreach ($family in 'at32a423','at32f423') {
    $dir = Join-Path $Packs "artery.$family/0.1.1/payload/sdk/vendor/Device"
    $fingerprint = @(
        (Get-FileHash "$dir/Include/$family.h").Hash
        (Get-FileHash "$dir/Firmware/Peripherals/inc/$($family)_flash.h").Hash
        (Get-FileHash "$dir/Firmware/Peripherals/inc/$($family)_crm.h").Hash
    ) -join ''
    if ($family -eq 'at32a423') {
        $expected = '49AEB7421C64D739B08DED6BA89BDEFE2D5A8BCC366E999BA98789E5C9235AA7' +
            'C683C6DDE1D3E5C19F05D2A72D85A4CB3C5050C9729BEC63C20D13F46036776C' +
            '8C9FDFA56340831E600A0223A5539F5E0FE41FB6D2AEF60D39801040FB4A4A08'
    } else {
        $expected = '27C227D6C6CBF589E4C205787FBD0AF3F0C6547EAB09EBA793D5A3D9B8BD314A' +
            'B3F38AAEE82D28FB3B52FBA8F1754E68984FC370BDE95BEB363391C9D2A251A0' +
            '177F59A5DE0EB4211F5ECAB194B38A4AA1DE9984869AE2864CC0180455E160B6'
    }
    if ($fingerprint -ne $expected) { throw "需要重新核对 $family 的闪存控制器。" }
}

function Confirm-WorkbenchPart([string]$Family, [string]$Id, [uint32]$Identity, [bool]$HasFpu) {
    $file = Join-Path $WorkbenchDevices "$Family/$Id.xml"
    $xml = [xml](Get-Content -LiteralPath $file -Raw)
    $info = $xml.SelectSingleNode('/Configuration/entry[@term="MCUBaseInfo"]')
    if ($info.SelectSingleNode('Member[@MCUName]').MCUName -ne $Id -or
        [uint32]$info.SelectSingleNode('Member[@PID]').PID -ne $Identity -or
        $ids[$Id].Fpu -ne $HasFpu) { throw "身份信息不一致 $Id" }
    # Work Bench 1.2.08 的 K8U7-4 XML 将 RAM 误列为 48 KiB，按数据手册表 2 与 DFP 保留 32 KiB。
    $ram = [uint32]$info.SelectSingleNode('Member[@SRAM]').SRAM
    if ($Id -in 'AT32A423K8U7-4','AT32F423K8U7-4' -and $ram -eq 49152) { $ram = 32768 }
    if ($ids[$Id].Device.ramBytes -ne $ram) { throw "SRAM 冲突 $Id" }
}

$lines = foreach ($part in $matchesById) {
    $identity = [Convert]::ToUInt32($part.Groups[1].Value,16)
    $id = $part.Groups[2].Value
    if (!$ids.ContainsKey($id)) { continue }
    $parts = @($id)
    if ($id -match '^AT32F41[35]') {
        Confirm-WorkbenchPart $id.Substring(0,8) $id $identity ($id -like 'AT32F413*')
    } elseif ($id -like 'AT32F423*') {
        $alternate = $id.Replace('AT32F423','AT32A423')
        Confirm-WorkbenchPart AT32F423 $id $identity $true
        Confirm-WorkbenchPart AT32A423 $alternate $identity $true
        $page = switch ([int]$part.Groups[3].Value) { 256 {2048} 128 {1024} 64 {1024} }
        if ($page -ne [int]$part.Groups[4].Value) { throw "扇区布局冲突 $id" }
        $parts += $alternate
    }
    foreach ($name in $parts) {
        $device = $ids[$name].Device
        if ($device.flashBytes -ne ([int]$part.Groups[3].Value * 1024)) { throw "容量冲突 $name" }
        [ordered]@{Device=$name; Identity=$identity; Flash=$device.flashBytes; Ram=$device.ramBytes; Fpu=$ids[$name].Fpu} | ConvertTo-Json -Compress
    }
}
if ($lines.Count -ne 126) { throw '缺少已核对的器件包或发现未验证的新料号。' }
Set-Content -LiteralPath $Output -Encoding utf8NoBOM -Value ("[`n  " + (($lines | Sort-Object) -join ",`n  ") + "`n]")
Write-Output "已生成 $($lines.Count) 个准确料号"
