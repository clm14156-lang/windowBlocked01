[CmdletBinding()]
param([Parameter(Mandatory)][string]$WorkDirectory)
$ErrorActionPreference='Stop'
$entries=@(Get-Content -LiteralPath (Join-Path $WorkDirectory 'PayloadFiles.iss') -Encoding UTF8)
$first=@{};$next=0;$service=@();$client=@();$protected=@()
foreach($line in $entries){
    if($line -notmatch '^Source: "([^"]+)"; DestDir: "([^"]+)"'){throw 'Invalid generated file entry'}
    $source=$matches[1];$destination=$matches[2]
    if(!$first.ContainsKey($source)){$first[$source]=$next;$next++}
    $record=[pscustomobject]@{Source=$source;First=$first[$source];Destination=$destination}
    if($destination -like '*\service-staging*'){$service+=$record}
    elseif($destination -like '*\client-staging*'){$client+=$record}
    elseif($destination -like '{app}*'){$protected+=$record}
}
if(!$service.Count -or !$client.Count -or $client.Count -ne $protected.Count){throw 'Incomplete generated file entries'}
for($i=0;$i -lt $client.Count;$i++){
    if($client[$i].Source -ne $protected[$i].Source){throw 'Client deployment modes read different source orders'}
    if($i -gt 0 -and $client[$i].First -lt $client[$i-1].First){throw 'Client extraction seeks backwards in the stored stream'}
}
$plan=@(Get-Content -LiteralPath (Join-Path $WorkDirectory 'ExtractionPlan.iss') -Encoding UTF8)
$section='';$actual=@{service=@();client=@()}
foreach($line in $plan){
    if($line -eq 'procedure ExtractServiceStaging;'){$section='service'}
    elseif($line -eq 'procedure ExtractClientStaging;'){$section='client'}
    elseif($line -match "^  ExtractStagedFile\('(.*)', ([0-9]+)\);$"){
        if(!$section){throw 'File appears outside generated extraction section'}
        $pattern=$matches[1].Replace("''", "'");$bytes=[long]$matches[2]
        $destination=if($section -eq 'service'){'service-staging'}else{'client-staging'}
        $prefix='{tmp}\FocusTimeTransaction\'+$destination+'\'
        if(!$pattern.StartsWith($prefix,[StringComparison]::Ordinal)){throw 'Incorrect extraction destination'}
        $relative=$pattern.Substring($prefix.Length).Replace('{{','{')
        $root=Join-Path $WorkDirectory $(if($section -eq 'service'){'service-payload'}else{'payload'})
        $sourceFile=Get-Item -LiteralPath (Join-Path $root $relative)
        if($sourceFile.Length -ne $bytes){throw 'Generated progress size differs from the actual packaged file'}
        $actual[$section]+=[pscustomobject]@{Source=$sourceFile.FullName;Bytes=$bytes}
    }
}
foreach($name in 'service','client'){
    $expected=if($name -eq 'service'){$service}else{$client}
    if($actual[$name].Count -ne $expected.Count){throw 'Extraction plan count differs from package entries'}
    for($i=0;$i -lt $expected.Count;$i++){
        if((Get-FileHash -LiteralPath $actual[$name][$i].Source).Hash -ne (Get-FileHash -LiteralPath $expected[$i].Source).Hash){throw 'Extraction plan order/content differs from package entries'}
    }
}
[pscustomobject]@{Passed=$true;ServiceFiles=$service.Count;ClientFiles=$client.Count;ClientInternalBacktracks=0;
    ServiceBytes=($actual.service|Measure-Object Bytes -Sum).Sum;ClientBytes=($actual.client|Measure-Object Bytes -Sum).Sum}|ConvertTo-Json
