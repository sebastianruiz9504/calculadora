"""Keep two score decimals in the existing Dataverse column.

Uses the metadata Web API because the Python SDK does not expose an existing
decimal column's Precision. No new tables, fields, or solution are created.
"""
import argparse
import copy
import json
import os
from pathlib import Path
from urllib.request import Request, urlopen
from auth import get_client, get_plugin_headers, get_token, load_env

TABLE = 'cr07a_contractrecord1'
ATTRIBUTE = 'cr07a_score'
PATH = "EntityDefinitions(LogicalName='" + TABLE + "')/Attributes(LogicalName='" + ATTRIBUTE + "')/Microsoft.Dynamics.CRM.DecimalAttributeMetadata"

def write(path, value):
    path.write_text(json.dumps(value, ensure_ascii=False, indent=2), encoding='utf-8')

def clean_metadata(value):
    if isinstance(value, dict):
        return {k: clean_metadata(v) for k, v in value.items() if k not in ('@odata.context', 'UserLocalizedLabel')}
    if isinstance(value, list):
        return [clean_metadata(v) for v in value]
    return value

def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--solution', required=True)
    parser.add_argument('--evidence', type=Path, required=True)
    parser.add_argument('--apply', action='store_true')
    args = parser.parse_args()
    load_env()
    if os.environ['DATAVERSE_URL'].rstrip('/') != 'https://orgc79ca19c.crm2.dynamics.com':
        raise RuntimeError('Unexpected environment')
    headers = get_plugin_headers('dv-metadata', get_token())
    headers.update({'Content-Type': 'application/json', 'MSCRM.MergeLabels': 'true',
                    'MSCRM.SolutionUniqueName': args.solution, 'Consistency': 'Strong'})
    base = os.environ['DATAVERSE_URL'].rstrip('/') + '/api/data/v9.2/'
    def request(method, path, body=None):
        data = None if body is None else json.dumps(body, ensure_ascii=False).encode('utf-8')
        with urlopen(Request(base + path, data=data, headers=headers, method=method), timeout=90) as r:
            content = r.read()
            return json.loads(content) if content else None
    current = request('GET', PATH)
    if current['LogicalName'] != ATTRIBUTE or current['AttributeType'] != 'Decimal' or current['IsManaged'] or not current['IsCustomizable']['Value']:
        raise RuntimeError('Unexpected/noncustomizable score column')
    args.evidence.mkdir(parents=True, exist_ok=True)
    if current['Precision'] >= 2:
        write(args.evidence / 'score-metadata-verified.json', current)
        print(json.dumps({'Changed': False, 'Precision': current['Precision']}))
        return
    with get_client('dv-metadata') as client:
        solutions = list(client.records.list('solution', filter="uniquename eq '" + args.solution.replace("'", "''") + "'", select=['solutionid', 'ismanaged'], top=2))
        if len(solutions) != 1 or solutions[0]['ismanaged']:
            raise RuntimeError('Expected one existing unmanaged solution')
        table = client.tables.get(TABLE)
        memberships = list(client.records.list('solutioncomponent', filter="objectid eq " + table.metadata_id + " and componenttype eq 1 and _solutionid_value eq " + solutions[0]['solutionid'], select=['solutioncomponentid'], top=1))
        if not memberships:
            raise RuntimeError('The existing table is not part of the selected solution')
    candidate = clean_metadata(copy.deepcopy(current))
    candidate['@odata.type'] = 'Microsoft.Dynamics.CRM.DecimalAttributeMetadata'
    candidate['Precision'] = 2
    before = args.evidence / 'score-metadata-backup.json'
    if before.exists():
        raise RuntimeError('A metadata backup already exists; reconcile before retrying')
    write(before, current)
    write(args.evidence / 'score-metadata-candidate.json', candidate)
    if not args.apply:
        print(json.dumps({'Changed': False, 'PlannedPrecision': 2}))
        return
    request('PUT', PATH, candidate)
    request('POST', 'PublishXml', {'ParameterXml': '<importexportxml><entities><entity>' + TABLE + '</entity></entities></importexportxml>'})
    after = request('GET', PATH)
    for field in ('MetadataId', 'LogicalName', 'SchemaName', 'MinValue', 'MaxValue', 'RequiredLevel', 'IsSecured', 'DisplayName', 'Description'):
        if clean_metadata(after[field]) != clean_metadata(current[field]):
            raise RuntimeError('Unexpected metadata change: ' + field)
    if after['Precision'] != 2:
        raise RuntimeError('Score precision was not updated')
    write(args.evidence / 'score-metadata-verified.json', after)
    print(json.dumps({'Changed': True, 'Precision': after['Precision'], 'Solution': args.solution}))

if __name__ == '__main__':
    main()
