<#
.SYNOPSIS
  Prints, in a few compact lines, the package details the ssisx maintainers ask for when a tool gap needs a real
  shape: Row Count variables and who else uses them, Sorts, destinations with no table name, split/derived-column
  expressions, bare-GUID component ids, Script Components, Data Conversion targets, and (optionally) a Data Flow
  Task's wiring. Read-only; no AI, no network; output is small enough to paste into a chat.

.EXAMPLE
  .\Get-GapDetails.ps1 -ExtractDir C:\out\extract -Name MarginReport,PN6OPTDN     # paths come from the spec files
  .\Get-GapDetails.ps1 -Package C:\Projs\SSIS_ProdProc1\MarginReport.dtsx
  .\Get-GapDetails.ps1 -Package .\MarginReport.dtsx,.\PN6OPTDN.dtsx -Wiring
  .\Get-GapDetails.ps1 -Package .\AccountInfoExport.dtsx -SourceSql 'Header Row'

.NOTES
  -ExtractDir the extract output folder (or its 'packages' subfolder); with -Name, each package's .dtsx path is read
              from <ExtractDir>\packages\<Name>.spec.json (the SourceDtsxPath field), so you never type a path.
  -Name       package names (the spec file names without .spec.json); several allowed.
  -Wiring     also print each Data Flow Task's wiring as 'From -> To' lines (long for big flows).
  -SourceSql  print the SQL command of OLE DB Sources whose name contains this text.
  Output is also saved next to each package as <name>.details.txt (never overwrites the .dtsx).
#>
param(
    [string[]]$Package = @(),
    [string]$ExtractDir,
    [string[]]$Name = @(),
    [switch]$Wiring,
    [string]$SourceSql
)
$ErrorActionPreference = 'Stop'

# Resolve -Name through the extracted spec files' SourceDtsxPath.
if ($Name.Count) {
    if (-not $ExtractDir) { throw "-Name needs -ExtractDir (the extract output folder)." }
    $pkgDir = if (Test-Path (Join-Path $ExtractDir 'packages')) { Join-Path $ExtractDir 'packages' } else { $ExtractDir }
    foreach ($n in $Name) {
        $specFile = Join-Path $pkgDir "$n.spec.json"
        if (-not (Test-Path $specFile)) { Write-Warning "no spec file: $specFile"; continue }
        $src = (Get-Content -LiteralPath $specFile -Raw | ConvertFrom-Json).SourceDtsxPath
        if (-not $src) { Write-Warning "$n.spec.json has no SourceDtsxPath"; continue }
        $Package += $src
    }
}
if (-not $Package.Count) { throw "Give -Package <file.dtsx>... or -ExtractDir <dir> -Name <package>..." }

function Cut([string]$s, [int]$n = 220) { if ($null -eq $s) { return '' }; $s = ($s -replace '\s+', ' ').Trim(); if ($s.Length -gt $n) { $s.Substring(0, $n) + '...' } else { $s } }

foreach ($path in $Package) {
    if (-not (Test-Path $path)) { Write-Warning "not found: $path"; continue }
    $out = New-Object System.Collections.Generic.List[string]
    function Emit([string]$s) { $out.Add($s); Write-Host $s }

    [xml]$doc = Get-Content -LiteralPath $path -Raw
    $nsm = New-Object System.Xml.XmlNamespaceManager($doc.NameTable)
    $nsm.AddNamespace('DTS', 'www.microsoft.com/SqlServer/Dts')
    $name = [IO.Path]::GetFileNameWithoutExtension($path)
    Emit "=== $name ==="

    $comps = $doc.SelectNodes('//*[local-name()="component"]')
    function Prop($node, [string]$pname) {
        $p = $node.SelectNodes('./*[local-name()="properties"]/*[local-name()="property"]') | Where-Object { $_.GetAttribute('name') -eq $pname } | Select-Object -First 1
        if ($p) { $p.InnerText } else { $null }
    }
    function Dft($node) {
        $cur = $node
        while ($cur -and $cur.LocalName -ne 'Executable') { $cur = $cur.ParentNode }
        if ($cur) { $cur.GetAttribute('ObjectName', 'www.microsoft.com/SqlServer/Dts') } else { '?' }
    }
    $raw = Get-Content -LiteralPath $path -Raw

    # 1. Row Count variables and every other place they are referenced
    $rc = @($comps | Where-Object { $_.GetAttribute('componentClassID') -eq 'Microsoft.RowCount' })
    if ($rc.Count) {
        Emit "ROW COUNT ($($rc.Count)):"
        foreach ($c in $rc) {
            $var = Prop $c 'VariableName'
            $short = ($var -split '::')[-1]
            # whole-word match so 'MatchedRows' does not hit a component named 'RC_MatchedRows'
            $rx = '(?<![A-Za-z0-9_])' + [regex]::Escape($short) + '(?![A-Za-z0-9_])'
            # everything beyond the component itself and the variable declaration (2 expected) is another use
            $users = @()
            foreach ($n in $doc.SelectNodes('//*')) {
                $isHit = $false
                foreach ($a in $n.Attributes) { if ($a.Value -match $rx) { $isHit = $true } }
                if (-not $isHit -and $n.HasChildNodes -and $n.FirstChild.NodeType -eq 'Text' -and $n.FirstChild.Value -match $rx) { $isHit = $true }
                if ($isHit -and -not ($n.LocalName -eq 'property' -and $n.GetAttribute('name') -eq 'VariableName') -and $n.LocalName -ne 'Variable') {
                    $where = Dft $n
                    $users += "$($n.LocalName)@$where"
                }
            }
            $users = $users | Select-Object -Unique | Select-Object -First 6
            Emit ("  '{0}' (in {1}) -> {2}; other references: {3}" -f $c.GetAttribute('name'), (Dft $c), $var, $(if ($users) { $users -join ', ' } else { 'NONE' }))
        }
    }

    # 2. Sorts
    $sorts = @($comps | Where-Object { $_.GetAttribute('componentClassID') -eq 'Microsoft.Sort' })
    if ($sorts.Count) {
        Emit ("SORT ($($sorts.Count)): " + (($sorts | ForEach-Object { "'$($_.GetAttribute('name'))' EliminateDuplicates=$(Prop $_ 'EliminateDuplicates')" }) -join '; '))
    }

    # 3. OLE DB / ADO NET destinations: how the table is named
    $dests = @($comps | Where-Object { $_.GetAttribute('componentClassID') -in 'Microsoft.OLEDBDestination' })
    foreach ($d in $dests) {
        Emit ("DEST '{0}': AccessMode={1} OpenRowset='{2}' OpenRowsetVariable='{3}' SqlCommand='{4}'" -f $d.GetAttribute('name'), (Prop $d 'AccessMode'), (Prop $d 'OpenRowset'), (Prop $d 'OpenRowsetVariable'), (Cut (Prop $d 'SqlCommand') 80))
    }

    # 4. Conditional Split conditions and Derived Column expressions
    foreach ($c in $comps | Where-Object { $_.GetAttribute('componentClassID') -eq 'Microsoft.ConditionalSplit' }) {
        foreach ($o in $c.SelectNodes('.//*[local-name()="output"]')) {
            $fe = Prop $o 'FriendlyExpression'
            if ($fe) { Emit ("SPLIT '{0}' case '{1}': {2}" -f $c.GetAttribute('name'), $o.GetAttribute('name'), (Cut $fe)) }
        }
    }
    foreach ($c in $comps | Where-Object { $_.GetAttribute('componentClassID') -eq 'Microsoft.DerivedColumn' }) {
        foreach ($oc in $c.SelectNodes('.//*[local-name()="outputColumn"]')) {
            $fe = Prop $oc 'FriendlyExpression'
            if (-not $fe) { $fe = Prop $oc 'Expression' }   # some outputs carry only the lineage-form Expression
            if ($fe) { Emit ("DERIVED '{0}'.{1} [{2}]: {3}" -f $c.GetAttribute('name'), $oc.GetAttribute('name'), $oc.GetAttribute('dataType'), (Cut $fe)) }
        }
    }

    # 5. Bare-GUID component ids (legacy components)
    $guid = @($comps | Where-Object { $_.GetAttribute('componentClassID') -match '^\{' })
    foreach ($g in $guid) { Emit ("GUID COMPONENT '{0}': {1}" -f $g.GetAttribute('name'), $g.GetAttribute('componentClassID')) }

    # 6. Script Components and Data Conversion targets
    foreach ($c in $comps | Where-Object { $_.GetAttribute('componentClassID') -eq 'Microsoft.ManagedComponentHost' }) {
        $outCols = @($c.SelectNodes('.//*[local-name()="output"][not(@isErrorOut="true")]/*[local-name()="outputColumns"]/*[local-name()="outputColumn"]') | ForEach-Object { $_.GetAttribute('name') })
        # ManagedComponentHost also hosts ADO NET Source/Destination: show the type name and the non-empty settings
        $utn = Prop $c 'UserComponentTypeName'
        $set = @($c.SelectNodes('./*[local-name()="properties"]/*[local-name()="property"]') | Where-Object { $_.GetAttribute('name') -notin 'SourceCode','BinaryCode','UserComponentTypeName' -and $_.InnerText.Trim() } | ForEach-Object { "$($_.GetAttribute('name'))=$(Cut $_.InnerText 80)" })
        Emit ("MANAGED COMPONENT '{0}' [{1}]: adds {2} output column(s){3}" -f $c.GetAttribute('name'), $utn, $outCols.Count, $(if ($outCols.Count -and $outCols.Count -le 12) { ': ' + ($outCols -join ',') } else { '' }))
        if ($set.Count -and $utn -notmatch 'ScriptComponentHost') { Emit ("    settings: " + ($set -join '; ')) }
    }
    foreach ($c in $comps | Where-Object { $_.GetAttribute('componentClassID') -eq 'Microsoft.DataConvert' }) {
        $t = @($c.SelectNodes('.//*[local-name()="outputColumn"]') | ForEach-Object { "$($_.GetAttribute('name')):$($_.GetAttribute('dataType'))" })
        Emit ("DATA CONVERSION '{0}': {1}" -f $c.GetAttribute('name'), ($t -join ', '))
    }

    # 7. Optional: SQL of named OLE DB sources, and wiring
    if ($SourceSql) {
        foreach ($c in $comps | Where-Object { $_.GetAttribute('componentClassID') -eq 'Microsoft.OLEDBSource' -and $_.GetAttribute('name') -like "*$SourceSql*" }) {
            Emit ("SOURCE SQL '{0}': {1}" -f $c.GetAttribute('name'), (Cut (Prop $c 'SqlCommand') 600))
        }
    }
    if ($Wiring) {
        foreach ($pipe in $doc.SelectNodes('//*[local-name()="pipeline"]')) {
            Emit ("WIRING in '{0}':" -f (Dft $pipe))
            foreach ($p in $pipe.SelectNodes('.//*[local-name()="path"]')) {
                $s = ($p.GetAttribute('startId') -split '\\')[-1]; $e = ($p.GetAttribute('endId') -split '\\')[-1]
                Emit "  $s -> $e"
            }
        }
    }

    $dest = [IO.Path]::ChangeExtension($path, '.details.txt')
    $out | Set-Content -LiteralPath $dest -Encoding UTF8
}
