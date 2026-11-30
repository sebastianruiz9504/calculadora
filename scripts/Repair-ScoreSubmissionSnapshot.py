"""Restore one pending score from its immutable provisioning request.

Reads use the Dataverse SDK. The installed SDK update method has no If-Match
option, so the single write uses documented Web API optimistic concurrency
with the SDK's ETag and the repository's shared authentication helper.
No verification/approval fields or flows are invoked.
"""
import argparse
import hashlib
import json
import re
from decimal import Decimal
from pathlib import Path
from urllib.error import HTTPError
from urllib.request import Request, urlopen
from auth import get_client, get_plugin_headers, get_token, load_env
import os

FIELDS = [
    'cr07a_contractrecord1id', 'createdon', 'modifiedon', 'cr07a_contractstartdate',
    'cr07a_score', 'cr07a_commission', 'cr07a_contractvalue', 'cr07a_verificado',
    'cr07a_aprovisionamientodetallelargo', 'cr07a_description', 'cr07a_adicionales',
    '_cr07a_vendedor_value', '_cr07a_cliente_value', '_cr07a_comercial_value',
    '_ownerid_value', 'cr07a_oferta_name', 'cr07a_esprimercontratoconelcliente',
]

def dump(path, value):
    path.write_text(json.dumps(value, ensure_ascii=False, indent=2), encoding='utf-8')

def header_decimal(description, label):
    match = re.search(r'(?m)^' + label + r':\s*([\d.]+)\s*$', description)
    if not match:
        raise RuntimeError('Missing exact numeric header: ' + label)
    return Decimal(match.group(1))

def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--record-id', required=True)
    parser.add_argument('--submission', type=Path, required=True)
    parser.add_argument('--flow-response', type=Path, required=True)
    parser.add_argument('--evidence', type=Path, required=True)
    parser.add_argument('--apply', action='store_true')
    parser.add_argument('--complete-score-only', action='store_true', help='Complete a repair previously rounded by the old one-decimal score column')
    args = parser.parse_args()
    load_env()
    if os.environ['DATAVERSE_URL'].rstrip('/') != 'https://orgc79ca19c.crm2.dynamics.com':
        raise RuntimeError('Unexpected Dataverse environment')
    if args.record_id != 'c32d557e-e1ec-f111-84e9-6045bd3b7fa5':
        raise RuntimeError('This repair is scoped to the authorized pending Cindy record')
    original = json.loads(args.submission.read_text(encoding='utf-8-sig'))
    response = json.loads(args.flow_response.read_text(encoding='utf-8-sig'))
    description = response['description']
    business_id = original['businessId']
    if business_id != 'ddd20b5d-1f6e-4745-b927-3bc7a6403bb9' or ('BusinessId: ' + business_id) not in description:
        raise RuntimeError('Wrong source business')
    exact_lines = json.loads(original['lineItemsJson'])
    restored_lines = json.loads(description.split('L\u00edneas:')[-1].split('BusinessId:')[0].strip())
    if restored_lines != exact_lines:
        raise RuntimeError('Published flow test did not retain the exact submitted lines')
    changes = {
        'cr07a_aprovisionamientodetallelargo': description,
        'cr07a_score': float(header_decimal(original['descriptionText'], 'Puntaje')),
        'cr07a_commission': float(header_decimal(original['descriptionText'], 'Comisi[o\u00f3]n')),
        'cr07a_contractvalue': float(header_decimal(original['descriptionText'], 'Venta total anual')),
    }
    args.evidence.mkdir(parents=True, exist_ok=True)
    plan_path = args.evidence / 'repair-plan.json'
    with get_client('dv-data') as client:
        current = client.records.retrieve('cr07a_contractrecord1', args.record_id, select=FIELDS)
        if current is None or not current.etag or current.get('cr07a_verificado') is not False:
            raise RuntimeError('The business is missing, changed, or already verified; no write is allowed')
        if current.get('_cr07a_vendedor_value') != original['requester']['systemUserId'] or current.get('_cr07a_cliente_value') != original['cliente']['clienteId']:
            raise RuntimeError('Source customer/seller does not match the pending record')
        if business_id not in (current.get('cr07a_aprovisionamientodetallelargo') or ''):
            raise RuntimeError('The target record belongs to another business')
        if current.get('cr07a_adicionales'):
            raise RuntimeError('The pending record contains additional edits; review before repairing')
        plan = {
            'RecordId': args.record_id, 'BusinessId': business_id, 'ETag': current.etag,
            'SubmissionSha256': hashlib.sha256(args.submission.read_bytes()).hexdigest(),
            'Before': dict(current), 'Changes': changes,
        }
        if not args.apply:
            if plan_path.exists():
                raise RuntimeError('A repair plan already exists; preserve the original backup')
            dump(plan_path, plan)
            print(json.dumps({'Mode': 'Prepared', 'ETag': current.etag, 'Points': changes['cr07a_score'],
                'Commission': changes['cr07a_commission'], 'Total': changes['cr07a_contractvalue'], 'Verified': False}))
            return
        approved_plan = json.loads(plan_path.read_text(encoding='utf-8'))
        patch = changes
        if args.complete_score_only:
            if plan['SubmissionSha256'] != approved_plan['SubmissionSha256'] or changes != approved_plan['Changes']:
                raise RuntimeError('Source changed since preparation')
            for field in FIELDS:
                if field in ('modifiedon', 'cr07a_score'):
                    continue
                expected = changes.get(field, approved_plan['Before'].get(field))
                if current.get(field) != expected:
                    raise RuntimeError('The partial repair changed unexpectedly: ' + field)
            rounded_score = float(Decimal(str(changes['cr07a_score'])).quantize(Decimal('0.1')))
            if current.get('cr07a_score') != rounded_score:
                raise RuntimeError('The stored score does not match the known precision loss')
            dump(args.evidence / 'repair-before-score-completion.json', {'ETag': current.etag, 'Record': dict(current)})
            patch = {'cr07a_score': changes['cr07a_score']}
        elif plan != approved_plan:
            raise RuntimeError('Record/source changed since preparation; nothing was written')
        headers = get_plugin_headers('dv-data', get_token())
        headers.update({'If-Match': current.etag, 'Content-Type': 'application/json', 'OData-Version': '4.0'})
        request = Request(os.environ['DATAVERSE_URL'].rstrip('/') + '/api/data/v9.2/cr07a_contractrecord1s(' + args.record_id + ')',
            data=json.dumps(patch, ensure_ascii=False).encode('utf-8'), headers=headers, method='PATCH')
        try:
            with urlopen(request, timeout=60) as result:
                if result.status != 204:
                    raise RuntimeError('Unexpected update response; read the record before retrying')
        except HTTPError as error:
            raise RuntimeError('Conditional repair failed with HTTP ' + str(error.code) + '; do not retry blindly') from None
        after = client.records.retrieve('cr07a_contractrecord1', args.record_id, select=FIELDS)
        if after is None:
            raise RuntimeError('Read-back did not find the repaired record')
        for field in FIELDS:
            if field == 'modifiedon':
                continue
            expected = changes[field] if field in changes else current.get(field)
            if after.get(field) != expected:
                raise RuntimeError('Read-back mismatch: ' + field)
        dump(args.evidence / 'repair-verified.json', {'RecordId': args.record_id, 'ETag': after.etag, 'Record': dict(after),
             'Verified': after.get('cr07a_verificado'), 'VerifiedFieldsUnchanged': True, 'RepairMatched': True})
        print(json.dumps({'Mode': 'Repaired', 'Points': after.get('cr07a_score'),
            'Commission': after.get('cr07a_commission'), 'Total': after.get('cr07a_contractvalue'), 'Verified': False}))

if __name__ == '__main__':
    main()
