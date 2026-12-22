# SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
# SPDX-License-Identifier: MIT

#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $Root
)

$ErrorActionPreference = 'Stop'
$uri = 'http://opcfoundation.org/UA/xRegistry/'
$retired = @(81, 87, 91, 100, 109)
$file = 'Opc.Ua.XRegistry.NodeSet2.xml'

function Assert-Sequence($Actual, $Expected, [string] $Subject) {
    if (($Actual -join ',') -cne ($Expected -join ',')) {
        throw "${Subject}: expected [$($Expected -join ',')], got [$($Actual -join ',')]."
    }
}

function Read-NodeSet([string] $RelativePath) {
    $document = [xml] (Get-Content -LiteralPath (Join-Path $Root $RelativePath) -Raw)
    $uris = @($document.UANodeSet.NamespaceUris.Uri)
    $index = 1 + [Array]::IndexOf($uris, $uri)
    if ($index -eq 0) {
        throw "Missing xRegistry namespace in $RelativePath"
    }
    $aliases = @{}
    foreach ($alias in $document.UANodeSet.Aliases.Alias) {
        $aliases.Add($alias.Alias, $alias.InnerText)
    }
    $nodes = @{}
    foreach ($node in $document.DocumentElement.SelectNodes('*[@NodeId]')) {
        $nodes.Add($node.GetAttribute('NodeId'), $node)
    }
    return @{ Document = $document; Prefix = "ns=$index;i="; NamespaceIndex = $index; Aliases = $aliases; Nodes = $nodes }
}

function Get-ReferenceTargets($Model, $Node, [string] $ReferenceType) {
    foreach ($reference in $Node.References.Reference) {
        $kind = $reference.GetAttribute('ReferenceType')
        if ($Model.Aliases[$kind]) {
            $kind = $Model.Aliases[$kind]
        }
        if ($kind -eq $ReferenceType -and $reference.GetAttribute('IsForward') -ne 'false') {
            $reference.InnerText
        }
    }
}

function Get-Closure($Model, [int[]] $Roots) {
    $pending = [Collections.Generic.Stack[string]]::new()
    $visited = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($id in $Roots) {
        $key = $Model.Prefix + $id
        if (-not $Model.Nodes.ContainsKey($key)) {
            throw "Missing Cloud referent: $key"
        }
        $pending.Push($key)
    }
    while ($pending.TryPop([ref] $key)) {
        if (-not $Model.Nodes.ContainsKey($key) -or -not $visited.Add($key)) {
            continue
        }
        $node = $Model.Nodes[$key]
        foreach ($element in $node.SelectNodes('descendant-or-self::*')) {
            foreach ($value in @($element.Attributes | ForEach-Object Value)) {
                if ($Model.Aliases[$value]) {
                    $value = $Model.Aliases[$value]
                }
                if ($Model.Nodes.ContainsKey($value)) {
                    $pending.Push($value)
                }
            }
            if ($element.LocalName -in 'Reference', 'Identifier') {
                $value = $element.InnerText
                if ($Model.Aliases[$value]) {
                    $value = $Model.Aliases[$value]
                }
                $pending.Push($value)
            }
        }
    }
    return @($visited | ForEach-Object { [int] $_.Substring($Model.Prefix.Length) } | Sort-Object)
}

function Get-DeclarationSignature($Model, [Xml.XmlElement] $Node) {
    $attributes = @(foreach ($attribute in $Node.Attributes) {
        if ($attribute.NamespaceURI -eq 'http://www.w3.org/2000/xmlns/' -or
            ($attribute.Name -eq 'IsForward' -and $attribute.Value -eq 'true')) {
            continue
        }
        $value = $Model.Aliases[$attribute.Value] ?? $attribute.Value
        "$($attribute.Name)=$value"
    })
    $text = (@($Node.ChildNodes | Where-Object NodeType -eq 'Text' | ForEach-Object Value) -join '').Trim()
    if ($Node.LocalName -eq 'Reference') {
        $text = $Model.Aliases[$text] ?? $text
    }
    $children = @(foreach ($child in $Node.SelectNodes('*')) {
        if ($child.LocalName -notin 'Description', 'DisplayName') {
            Get-DeclarationSignature $Model $child
        }
    })
    if ($Node.LocalName -eq 'References') {
        $children = @($children | Sort-Object -CaseSensitive)
    }
    $attributes = @($attributes | Sort-Object -CaseSensitive)
    return "$($Node.Name)[$($attributes -join '|')]($text)[$($children -join '|')]"
}

function Get-ChangedDeclarationIds($Before, $After, [int[]] $Ids) {
    foreach ($id in $Ids) {
        $left = $Before.Nodes[$Before.Prefix + $id]
        $right = $After.Nodes[$After.Prefix + $id]
        if ((Get-DeclarationSignature $Before $left) -cne (Get-DeclarationSignature $After $right)) {
            $id
        }
    }
}

$target = Read-NodeSet "cloud\model\$file"
$previous = Read-NodeSet "previous\model\$file"
$tested = Read-NodeSet "tested\model\$file"
$sdk = Read-NodeSet "sdk-baseline\src\Opc.Ua.XRegistry\$file"
Assert-Sequence @($sdk.Nodes.Count, $tested.Nodes.Count, $previous.Nodes.Count, $target.Nodes.Count) `
    @(131, 397, 384, 436) 'Distinct SDK baseline, tested, previous and target editions'
Assert-Sequence @($target.Document.DocumentElement.SelectNodes("*[local-name()='UADataType']").Count) @(55) 'DataTypes'

$csv = Get-Content -LiteralPath (Join-Path $Root 'cloud\model\Opc.Ua.XRegistry.NodeIds.csv') |
    ConvertFrom-Csv -Header Symbol, Id, NodeClass
$csvIds = @($csv | ForEach-Object { [int] $_.Id } | Sort-Object)
$targetIds = @($target.Nodes.Keys | ForEach-Object { [int] $_.Substring($target.Prefix.Length) } | Sort-Object)
Assert-Sequence $csvIds $targetIds 'Model CSV and NodeSet allocations'

$layouts = @(
    @{ Id = 10; Binary = 11; Json = 12; Field = 'Views'; Type = 'i=12'; Optional = 'true'; Rank = '1'; Subtypes = '' }
    @{ Id = 128; Binary = 129; Json = 130; Field = 'Views'; Type = 'i=12'; Optional = 'true'; Rank = '1'; Subtypes = '' }
    @{ Id = 224; Binary = 225; Json = 226; Field = 'Views'; Type = 'i=12'; Optional = ''; Rank = '1'; Subtypes = '' }
    @{ Id = 260; Binary = 261; Json = 262; Field = 'Constraints'; Type = 'ns=1;i=447'; Optional = ''; Rank = ''; Subtypes = 'true' }
)
foreach ($layout in $layouts) {
    $id = $layout.Id
    $old = $previous.Nodes[$previous.Prefix + $id]
    $new = $target.Nodes[$target.Prefix + $id]
    foreach ($entry in @(@{ Model = $previous; Node = $old }, @{ Model = $target; Node = $new })) {
        $ids = @($layout.Binary, $layout.Json | ForEach-Object { $entry.Model.Prefix + $_ })
        Assert-Sequence @(Get-ReferenceTargets $entry.Model $entry.Node 'i=38') $ids "Encoding IDs $id"
        Assert-Sequence @($ids | ForEach-Object { $entry.Model.Nodes[$_].GetAttribute('BrowseName') }) `
            @('Default Binary', 'Default JSON') "Encoding roles $id"
    }
    $last = $new.Definition.Field[-1]
    Assert-Sequence @($last.Name, $last.DataType, $last.GetAttribute('IsOptional'), $last.GetAttribute('ValueRank'),
        $last.GetAttribute('AllowSubTypes')) @($layout.Field, $layout.Type, $layout.Optional, $layout.Rank, $layout.Subtypes) `
        "Appended field $id"
    Assert-Sequence @($new.Definition.Field | ForEach-Object Name) @($old.Definition.Field.Name + $layout.Field) `
        "Field order $id"
}
$oldAvailable = $previous.Nodes[$previous.Prefix + 128].Definition.Field[0]
$newAvailable = $target.Nodes[$target.Prefix + 128].Definition.Field[0]
Assert-Sequence @($oldAvailable.Name, $oldAvailable.GetAttribute('IsOptional'), $newAvailable.Name,
    $newAvailable.GetAttribute('IsOptional')) @('Available', '', 'Available', 'true') 'Snapshot Available becomes optional'

foreach ($id in $retired) {
    $name = $previous.Nodes[$previous.Prefix + $id].GetAttribute('BrowseName')
    if (-not $name.EndsWith(':Changed', [StringComparison]::Ordinal) -or $id -in $targetIds) {
        throw "Changed declaration $id is not retired."
    }
}

$metaverseChanges = @(1, 2, 3, 10, 80, 86, 90, 99, 108, 128, 269)
$consumers = @(
    @{ Directory = 'wot'; Model = 'Opc.Ua.WoTCon'; Roots = @(1, 2, 3, 115, 118, 132, 388); Count = 299
        Removed = @(); Changed = @(2, 10, 99, 128) }
    @{ Directory = 'ai'; Model = 'Opc.Ua.AiModelManagement'; Roots = @(1, 2, 3, 115, 132, 388); Count = 292
        Removed = $retired; Changed = $metaverseChanges }
    @{ Directory = 'binding'; Model = 'Opc.Ua.OpenUsd'; Roots = @(1, 2, 3, 115, 132, 388); Count = 292
        Removed = $retired; Changed = $metaverseChanges }
)
foreach ($consumer in $consumers) {
    $directory = $consumer.Directory
    $referencing = Read-NodeSet "$directory\model\$($consumer.Model).NodeSet2.xml"
    $pattern = [regex]::Escape($referencing.Prefix) + '([0-9]+)\b'
    $roots = @([regex]::Matches($referencing.Document.OuterXml, $pattern) |
        ForEach-Object { [int] $_.Groups[1].Value } | Sort-Object -Unique)
    Assert-Sequence $roots $consumer.Roots "$directory direct Cloud roots"
    $vendor = Read-NodeSet "$directory\model\dependencies\$file"
    $old = Get-Closure $vendor $roots
    $new = Get-Closure $target $roots
    Assert-Sequence @($old.Count, $new.Count) @($consumer.Count, 310) "$directory reachable declarations"
    Assert-Sequence @($old | Where-Object { $_ -notin $new }) $consumer.Removed "$directory removed referents"
    $added = if ($directory -eq 'wot') { 439..449 } else { (393..404) + (439..449) }
    Assert-Sequence @($new | Where-Object { $_ -notin $old }) $added "$directory newly reachable declarations"
    $retained = @($old | Where-Object { $_ -in $new })
    Assert-Sequence @(Get-ChangedDeclarationIds $vendor $target $retained) $consumer.Changed `
        "$directory changed declarations retaining their NodeIds"
}

$procedure = @(Select-String -LiteralPath (Join-Path $Root 'cloud\source\xregistry\ctt-tests.md') `
    -Pattern '^\| XREG-CTT-182 \|')
Assert-Sequence @($procedure.Count) @(1) 'XREG-CTT-182 authored procedure'
foreach ($id in 1, 2, 3, 137) {
    $type = $target.Nodes[$target.Prefix + $id]
    Assert-Sequence @($type.GetAttribute('BrowseName')) `
        @("$($target.NamespaceIndex):$(@{ 1 = 'RegistryType'; 2 = 'GroupType'; 3 = 'ResourceType'; 137 = 'MetadataResourceType' }[$id])") `
        "XREG-CTT-182 qualified BrowseName $id"
    if ($id -ne 137) {
        Assert-Sequence @($type.GetAttribute('IsAbstract')) @('true') "XREG-CTT-182 IsAbstract $id"
    }
    Assert-Sequence @(Get-ReferenceTargets $target $type 'i=17603') @($target.Prefix + 379) "XREG-CTT-182 interface $id"
}
$interface = $target.Nodes[$target.Prefix + 379]
Assert-Sequence @($interface.GetAttribute('IsAbstract')) @('true') 'XREG-CTT-182 interface IsAbstract'
$members = @(Get-ReferenceTargets $target $interface 'i=46') + @(Get-ReferenceTargets $target $interface 'i=47')
Assert-Sequence @($members | ForEach-Object { $target.Nodes[$_].GetAttribute('BrowseName') } | Sort-Object) `
    @('1:CreatedAt', '1:Description', '1:Documentation', '1:Epoch', '1:Labels', '1:ModifiedAt', '1:Name', '1:Xid') `
    'XREG-CTT-182 interface declarations'
foreach ($member in $members) {
    Assert-Sequence @(Get-ReferenceTargets $target $target.Nodes[$member] 'i=37') @('i=80') `
        "XREG-CTT-182 Optional $member"
}
Write-Output 'Cloud model source checks passed (XREG-CTT-182 source only).'
