# 对照随 IDE 的 xPack OpenOCD 0.12.0+dev-02228-ge5888bda3 与 StudioX 格式 1 器件包。
# 只读本地输入，不下载资料。运行时只使用嵌入的数值表，工程不能提供执行脚本。
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackDirectory,
    [Parameter(Mandatory)][string]$DriverDirectory,
    [Parameter(Mandatory)][string]$OutputFile
)
$ErrorActionPreference = 'Stop'
$hashes = @{
    'numicro.c' = 'C460DB75C870AF49C89953FF2F148761ED50C2BAC3D184F5C09C086009810681'
    'at91samd.c' = 'E34A9FE35843FBC9303DC219972EA87F47647237B263691F91DB6701B156B516'
    'atsame5.c' = 'AE463D77490F17A54C07B57D0609CDCA120DD14585D0495464FA728DB08778EC'
    'stm32f1x.c' = '358ACE3E33F3859C89E89192BE56AF7F89C7BBA01F34D0944EB5AF6B016B6626'
    'nrf5.c' = '4BE1ED0E0C737C7ECB94CD0B2D97EE16F74DB9F0CDD873F0EF173E68B5EE912A'
}
$identities = @{}
foreach ($file in $hashes.Keys) {
    $path = Join-Path $DriverDirectory $file
    if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $hashes[$file]) { throw "Unexpected driver $file" }
    foreach ($line in [IO.File]::ReadLines([IO.Path]::GetFullPath($path))) {
        if ($file -eq 'numicro.c' -and $line -cmatch '^\s*\{"([A-Za-z0-9]+)",\s*(0x\w+),\s*NUMICRO_BANKS_GENERAL\(\s*(\d+)\s*\*\s*1024,\s*(\d+)\s*\*\s*1024,') {
            if ($Matches[1] -eq 'UNKNOWN') { continue }
            $identities[$Matches[1]] = @{ id=[uint32]$Matches[2]; flash=1024*[int]$Matches[3]; shared=([int]$Matches[4] -eq 0) }
        }
        if ($file -in 'at91samd.c','atsame5.c' -and $line -cmatch '^\s*\{\s*(0x\w+),\s*"(SAMD(21|51)[A-Z0-9]+)",\s*(\d+),\s*(\d+)') {
            $family = if ($Matches[3] -eq '21') { 0x10010000 } else { 0x60060000 }
            $identities['AT'+$Matches[2]] = @{ id=$family -bor [int]$Matches[1]; flash=1024*[int]$Matches[4]; ram=1024*[int]$Matches[5] }
        }
    }
}
# 驱动表中的 DEV_ID 0x410 也用于 STM32，必须同时核对 REV_ID 和准确的容量。
$gd = @{
    'gigadevice.gd32f1x0' = @('m3',0x13030410,64)
    'gigadevice.gd32f3x0' = @('m4',0x17040410,128)
    'gigadevice.gd32e23x' = @('m23',0x19090410,64)
}
$nuPacks = 'm051','m0519','m058s','m451','mini51','mini58','nano100an','nano100bn','nano103','nano112','nuc029ae','nuc029an','nuc100','nuc122','nuc200','nuc230-240','nuc400'
$records = @{}
foreach ($manifest in Get-ChildItem -Path (Join-Path $PackDirectory '*/*/payload/manifest.json') -File) {
    $pack = [IO.File]::ReadAllText($manifest.FullName) | ConvertFrom-Json -Depth 120
    if ($pack.formatVersion -ne 1 -or $pack.id -cne $manifest.Directory.Parent.Parent.Name -or $pack.version -cne $manifest.Directory.Parent.Name) { throw $manifest.FullName }
    foreach ($d in $pack.devices) {
        if ($d.openOcd -or $d.architecture -cne 'arm' -or $d.toolsetId -cne 'arm.gnu' -or $d.toolsetVersion -cne '1.0.0' -or
            $d.compilerId -cne 'arm-gnu-15.2.rel1' -or $d.ramOrigin -ne 0x20000000 -or $d.ramBytes -lt 1024 -or $d.flashBytes -le 0) { continue }
        $core = $d.cpuFlags[0] -creplace '^-mcpu=cortex-',''
        $entry = $identities[$d.id]
        $shared = $false
        if ($gd.ContainsKey($pack.id)) {
            $rule = $gd[$pack.id]
            if ($core -cne $rule[0] -or $d.flashOrigin -ne 0x08000000 -or $d.flashBytes -gt $rule[2]*1024) { continue }
            $driver = 'gd32'
            $id = $rule[1]
        } elseif ($d.flashOrigin -ne 0) {
            continue
        } elseif ($pack.id -cmatch '^nuvoton\.(.+)$' -and $Matches[1] -cin $nuPacks -and $core -cin 'm0','m4' -and
                  $entry -and $entry.flash -eq $d.flashBytes -and $entry.id -ne 0) {
            $driver = 'numicro'
            $id = $entry.id
            $shared = $entry.shared
        } elseif ($pack.id -cin 'microchip.samd21','microchip.samd51' -and $entry -and $entry.flash -eq $d.flashBytes -and $d.ramBytes -le $entry.ram) {
            $driver = if ($pack.id -ceq 'microchip.samd21') { 'samd21' } else { 'samd51' }
            $id = $entry.id
        } elseif ($d.id -cmatch '^nRF(52805|52810|52811|52820|52832|52833|52840)_xx(A[AB])$' -and $pack.id -ceq ('nordic.nrf'+$Matches[1]) -and $core -ceq 'm4') {
            $driver = 'nrf52'
            $id = [Convert]::ToInt32($Matches[1],16)
        } else {
            continue
        }
        $key = $pack.id + '/' + $d.id
        $item = [ordered]@{ pack=$pack.id; device=$d.id; driver=$driver; core=$core; flash=$d.flashBytes; ram=$d.ramBytes; identity=$id; shared=$shared }
        $line = $item | ConvertTo-Json -Compress
        if ($records.ContainsKey($key) -and $records[$key] -cne $line) { throw "Conflicting layout $key" }
        $records[$key] = $line
    }
}
if ($records.Count -eq 0) { throw "No known devices" }
$keys = [string[]]$records.Keys
[Array]::Sort($keys, [StringComparer]::Ordinal)
$lines = foreach ($key in $keys) { '  '+$records[$key] }
[IO.File]::WriteAllText([IO.Path]::GetFullPath($OutputFile), "[`n" + ($lines -join ",`n") + "`n]`n", [Text.UTF8Encoding]::new($false))
Write-Output "Generated $($keys.Length) exact target profiles."
