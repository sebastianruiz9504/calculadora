# Shared, deterministic transformation for the deployed provisioning flow.
# It changes the numeric contract and score snapshot only; no connector calls.
function Copy-ScoreJson($Value) {
    ConvertFrom-Json -InputObject (ConvertTo-Json -InputObject $Value -Depth 100 -Compress) -AsHashtable -DateKind String
}

function ConvertTo-ScoreCanonicalValue($Value) {
    if ($Value -is [System.Collections.IDictionary]) {
        $result = [ordered]@{}
        foreach ($key in @($Value.Keys | Sort-Object -CaseSensitive)) { $result[$key] = ConvertTo-ScoreCanonicalValue $Value[$key] }
        return $result
    }
    if ($Value -is [array]) {
        $items = [System.Collections.Generic.List[object]]::new()
        foreach ($entry in $Value) { $items.Add((ConvertTo-ScoreCanonicalValue $entry)) }
        return ,$items.ToArray()
    }
    return $Value
}

function Get-ScoreJsonHash($Value) {
    $json = ConvertTo-Json -InputObject (ConvertTo-ScoreCanonicalValue $Value) -Depth 100 -Compress
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($json)))
}

function Get-ScoreEditableFlow($Flow) {
    [ordered]@{
        displayName = $Flow.properties.displayName
        state = $Flow.properties.state
        definition = $Flow.properties.definition
        connectionReferences = $Flow.properties.connectionReferences
    }
}

function New-ProvisioningScoreContract($Flow) {
    if ($Flow.name -ne 'cd832a5e-56e4-41b2-adf5-e2d130a5d468' -or $Flow.properties.displayName -ne 'Aprovisionamientos' -or $Flow.properties.state -ne 'Started') {
        throw 'Unexpected provisioning flow identity or state.'
    }
    $candidate = Copy-ScoreJson (Get-ScoreEditableFlow $Flow)
    $definition = $candidate.definition
    $schema = $definition.triggers.manual.inputs.schema.properties
    foreach ($field in @('puntaje','comision','prorrateoFactor','ventaMensualTotal','ventaTotal','ventaTotalAnual','cr07a_contractvalue')) {
        $schema.resultado.properties[$field] = @{type='number'}
    }
    $schema['cr07a_contractvalue'] = @{type='number'}
    foreach ($field in @('number','costoUnd','ventaUnd','margenPorcentaje','suggestedRetailPrice','acelerador','ventaMensual','ventaTotal')) {
        $schema.lineItems.items.properties[$field] = @{type='number'}
    }
    $schema.lineItems.items.properties['esUpgrade'] = @{type='boolean'}
    $schema.lineItems.items.properties['upgrade'] = @{type=@('object','null')}

    $actions = $definition.actions
    $parameters = $actions.Condition.actions.Add_a_new_row_1.inputs.parameters
    if ($parameters.entityName -ne 'cr07a_contractrecord1s' -or $parameters.'item/cr07a_aprovisionamientodetallelargo' -notin @("@outputs('ResumenAngie')", "@outputs('DetallePuntajes')")) {
        throw 'The score persistence action has changed.'
    }
    # Older calculator clients already send an exact header and lineItemsJson.
    # Keep those values, even if their human-readable Markdown table is rounded.
    $snapshotExpression = @'
@if(empty(triggerBody()?['lineItemsJson']), concat(if(empty(triggerBody()?['descriptionText']), outputs('ResumenAngie'), triggerBody()?['descriptionText']), decodeUriComponent('%0A'), 'BusinessId: ', coalesce(triggerBody()?['businessId'], '-')), concat(if(empty(triggerBody()?['descriptionText']), first(split(outputs('ResumenAngie'), 'Lineas:')), first(split(triggerBody()?['descriptionText'], 'Líneas:'))), decodeUriComponent('%0A'), 'Líneas:', decodeUriComponent('%0A'), triggerBody()?['lineItemsJson'], decodeUriComponent('%0A'), 'BusinessId: ', coalesce(triggerBody()?['businessId'], '-')))
'@
    $actions['DetallePuntajes'] = @{
        type='Compose'; runAfter=@{ResumenAngie=@('Succeeded')}; inputs=$snapshotExpression.Trim()
    }
    $actions.Start_and_wait_for_an_approval.runAfter = @{DetallePuntajes=@('Succeeded')}
    $parameters['item/cr07a_aprovisionamientodetallelargo'] = "@outputs('DetallePuntajes')"
    $parameters['item/cr07a_contractvalue'] = "@coalesce(triggerBody()?['resultado']?['cr07a_contractvalue'], triggerBody()?['resultado']?['ventaTotalAnual'], triggerBody()?['resultado']?['ventaTotal'], 0)"

    if ($actions.ResumenAngie.inputs -notmatch 'Tipo negocio:') {
        $metadata = @'
Tipo negocio: @{coalesce(triggerBody()?['scenario']?['dealTypeLabel'], '-')}
Requiere prorrateo: @{if(equals(triggerBody()?['scenario']?['requiresProration'], true), 'Si', 'No')}
Inicio: @{coalesce(triggerBody()?['scenario']?['startDate'], '-')}
Final: @{coalesce(triggerBody()?['scenario']?['endDate'], '-')}
Solicitante:
'@
        $actions.ResumenAngie.inputs = $actions.ResumenAngie.inputs.Replace('Solicitante:', $metadata.TrimEnd())
    }
    return $candidate
}
