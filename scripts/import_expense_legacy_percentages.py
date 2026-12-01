"""Apply only the approved legacy percentage preview, with snapshots and audit.

Official SDK reads handle paging. Conditional multi-table changesets use the Web
API because SDK record updates expose neither If-Match nor a general changeset.
No subdivision is inferred: unit-only shares remain drafts until reviewed.
"""
import argparse
import hashlib
import json
import re
import uuid
from datetime import datetime, timezone
from decimal import Decimal, ROUND_HALF_UP
from pathlib import Path

import requests
from azure.identity import AzureCliCredential
from PowerPlatform.Dataverse.client import DataverseClient
from PowerPlatform.Dataverse.core.config import OperationContext
from provision_expense_percentage_views import FIELDS, REVIEW, PROJECTION, projection, plain

ORG='https://orgc79ca19c.crm2.dynamics.com'
TENANT='cab7ea42-4a21-4548-952f-fcde81f2bdd6'
TABLE='cr07a_gastodelaempresa'
PK=TABLE+'id'
JSON_FIELD='cr07a_distribucionjson'
MIGRATION='expense-centers-2026-approved-20261201'
AUTHOR='Migracion historica 2026 - lote aprobado 870'
APPROVED={'matches_base','matches_total','rounding_up_to_1_peso','matches_net_total'}
SOURCE=['statecode','cr07a_fechaemision','cr07a_cloud','cr07a_copiers','cr07a_total','cr07a_iva','cr07a_totalantesdeiva','cr07a_categoria','cr07a_prefijo','cr07a_folio','cr07a_nombreemisor','cr07a_nitemisor','cr07a_descripcion','cr07a_retefuente','cr07a_reteica','cr07a_reteiva','cr07a_valorpago']
DISTRIBUTION=[JSON_FIELD,'cr07a_distribucionestado','cr07a_distribucionrevision',*PROJECTION]
D=lambda value: Decimal(str(value or 0))
NUMERIC=set(PROJECTION+['statecode','cr07a_cloud','cr07a_copiers','cr07a_total','cr07a_iva','cr07a_totalantesdeiva','cr07a_categoria','cr07a_retefuente','cr07a_reteica','cr07a_reteiva','cr07a_distribucionrevision'])

def saved(path, value):
    path.write_text(json.dumps(value,ensure_ascii=False,indent=2,default=str),encoding='utf-8')

def fields_equal(a,b,fields):
    def equal(k):
        x,y=a.get(k),b.get(k)
        if x is None or y is None: return x is y
        return D(x)==D(y) if k in NUMERIC else x==y
    return all(equal(k) for k in fields)

def shares_for(approved,basis):
    shares=[{'code':unit,'percent':float(D(approved[key]))} for unit,key in [('101','cloud_pct'),('102','copiers_pct')] if D(approved[key])>0]
    assert sum(D(s['percent']) for s in shares)==100
    for share in shares:
        share['amount']=(basis*D(share['percent'])/100).quantize(Decimal('.01'),rounding=ROUND_HALF_UP)
    largest=max(range(len(shares)),key=lambda i:shares[i]['percent'])
    shares[largest]['amount']+=basis-sum(s['amount'] for s in shares)
    for share in shares: share['amount']=float(share['amount'])
    return shares

def identifier(rid,suffix):
    return str(uuid.uuid5(uuid.NAMESPACE_URL,f'{ORG}/{MIGRATION}/{rid}/{suffix}'))

def operations(row,approved,sha,timestamp):
    rid=row[PK]
    basis=D(row['cr07a_totalantesdeiva'])
    shares=shares_for(approved,basis)
    snapshot={'base':float(basis),'revision':1,'status':'draft','author':AUTHOR,'reviewedAt':timestamp,
        'note':'Porcentajes recuperados de los importes historicos Cloud/Copiers. Subdivisiones pendientes de revision.',
        'ruleId':'','shares':shares,'migrationId':MIGRATION,
        'legacySource':{'cloud':row.get('cr07a_cloud'),'copiers':row.get('cr07a_copiers'),'basisCheck':approved['classification'],'approvedPreviewSha256':sha}}
    encoded=json.dumps(snapshot,ensure_ascii=False,separators=(',',':'))
    update=projection(encoded)
    update.update({JSON_FIELD:encoded,'cr07a_distribucionestado':'draft','cr07a_distribucionrevision':1})
    doc=''.join(str(row.get('cr07a_'+key) or '') for key in ['prefijo','folio'])
    parent=f'/cr07a_gastodelaempresas({rid})'
    ops=[(TABLE+'s',rid,update,row['@odata.etag'],False),
        ('cr07a_gastorevisions',identifier(rid,'audit'),{'cr07a_name':f'{doc} - revision historica 2026','cr07a_tipo':'allocation','cr07a_estado':'draft','cr07a_autor':AUTHOR,'cr07a_json':encoded,'cr07a_revision':1,'cr07a_GastoRef@odata.bind':parent},None,True)]
    for share in shares:
        ops.append(('cr07a_gastodistribucions',identifier(rid,'line-'+share['code']),{'cr07a_name':f'{doc} - {share["code"]} - subdivision pendiente','cr07a_codigo':share['code'],'cr07a_porcentaje':share['percent'],'cr07a_valor':share['amount'],'cr07a_revision':1,'cr07a_estado':'draft','cr07a_autor':AUTHOR,'cr07a_GastoRef@odata.bind':parent},None,True))
    return snapshot,ops

def commit_batch(http,credential,ops):
    batch='batch_'+uuid.uuid4().hex
    change='changeset_'+uuid.uuid4().hex
    body=[f'--{batch}\r\nContent-Type: multipart/mixed; boundary={change}\r\n']
    for i,(entity,rid,payload,etag,create) in enumerate(ops,1):
        if not create: assert re.fullmatch(r'W/"[0-9]+"',etag)
        concurrency='If-None-Match: *' if create else 'If-Match: '+etag
        body.append(f'--{change}\r\nContent-Type: application/http\r\nContent-Transfer-Encoding: binary\r\nContent-ID: {i}\r\n\r\nPATCH /api/data/v9.2/{entity}({rid}) HTTP/1.1\r\nContent-Type: application/json\r\n{concurrency}\r\n\r\n'+json.dumps(payload,ensure_ascii=False,separators=(',',':')))
    body.append(f'--{change}--\r\n--{batch}--\r\n')
    response=http.post(ORG+'/api/data/v9.2/$batch',data='\r\n'.join(body).encode('utf-8'),headers={'Authorization':'Bearer '+credential.get_token(ORG+'/.default').token,'Content-Type':'multipart/mixed; boundary='+batch},timeout=150)
    if not response.ok or re.search(r'HTTP/1\.1\s+[45]\d\d',response.text):
        raise RuntimeError('Atomic batch failed; reread before retrying: '+response.text[:1800])
    assert len(re.findall(r'HTTP/1\.1\s+20[014]',response.text))==len(ops), 'Unexpected batch response count'

def read_all(client):
    return {r[PK]:r for r in (plain(x) for x in client.records.list(TABLE,select=[PK,*SOURCE,*DISTRIBUTION]))}

def main():
    parser=argparse.ArgumentParser()
    parser.add_argument('--preview',required=True)
    parser.add_argument('--approved-sha256',required=True)
    parser.add_argument('--output',required=True)
    parser.add_argument('--apply',action='store_true')
    args=parser.parse_args()
    preview_path=Path(args.preview).resolve()
    sha=hashlib.sha256(preview_path.read_bytes()).hexdigest()
    assert sha.lower()==args.approved_sha256.lower(), 'Approved preview changed'
    proposal=json.loads(preview_path.read_text(encoding='utf-8'))
    selected={r['id']:r for r in proposal['records'] if r['classification'] in APPROVED and r['active'] and not r['saved']}
    excluded={r['id']:r for r in proposal['records'] if r['id'] not in selected}
    assert len(selected)==870 and len(excluded)==124
    original={r[PK]:r for r in json.loads((preview_path.parent/'live-expenses.json').read_text(encoding='utf-8'))['records']}
    for r in json.loads((preview_path.parent/'live-retentions.json').read_text(encoding='utf-8')):
        original[r[PK]].update({k:v for k,v in r.items() if k!='@odata.etag'})
    output=Path(args.output).resolve();output.mkdir(parents=True,exist_ok=True)
    credential=AzureCliCredential(tenant_id=TENANT)
    context=OperationContext(user_agent_context='app=dataverse-skills/1.16.0;skill=dv-data;agent=codex')
    with DataverseClient(ORG,credential,context=context) as client:
        current=read_all(client)
        if not (output/'before.json').exists(): saved(output/'before.json',current)
        before=json.loads((output/'before.json').read_text(encoding='utf-8'))
        planned=[];already=[];conflicts=[]
        timestamp=datetime.now(timezone.utc).isoformat()
        for rid,approved in selected.items():
            row=current.get(rid)
            if row is None or not fields_equal(row,original[rid],SOURCE):
                conflicts.append({'id':rid,'reason':'Source changed or missing','fields':[k for k in SOURCE if row is None or not fields_equal(row,original[rid],[k])]});continue
            raw=row.get(JSON_FIELD)
            if raw:
                existing=json.loads(raw)
                if (existing.get('migrationId')==MIGRATION and existing.get('revision')==1 and existing.get('status')=='draft'
                    and existing.get('legacySource',{}).get('approvedPreviewSha256')==sha
                    and existing.get('shares')==shares_for(approved,D(row['cr07a_totalantesdeiva']))):
                    already.append(rid);continue
                conflicts.append({'id':rid,'reason':'Another allocation already exists'});continue
            if not fields_equal(row,original[rid],DISTRIBUTION):
                conflicts.append({'id':rid,'reason':'Distribution fields changed'});continue
            snapshot,ops=operations(row,approved,sha,timestamp)
            planned.append({'id':rid,'snapshot':snapshot,'operations':ops})
        saved(output/'preflight.json',{'environment':ORG,'migration':MIGRATION,'approved_sha256':sha,'selected':len(selected),'already':len(already),'to_apply':len(planned),'excluded':len(excluded),'conflicts':conflicts,'apply':args.apply,'timestamp':timestamp})
        print(json.dumps({'selected':len(selected),'to_apply':len(planned),'already':len(already),'excluded':len(excluded),'conflicts':len(conflicts),'apply':args.apply}),flush=True)
        assert not conflicts, 'Approved records changed; see preflight.json'
        saved(output/'plan.json',planned)
        if not args.apply: return
        with requests.Session() as http:
            http.headers['User-Agent']='app=dataverse-skills/1.16.0;skill=dv-data;agent=codex'
            for offset in range(0,len(planned),50):
                group=planned[offset:offset+50]
                commit_batch(http,credential,[op for row in group for op in row['operations']])
                with (output/'applied.jsonl').open('a',encoding='utf-8') as journal:
                    journal.write(json.dumps({'ids':[r['id'] for r in group],'at':datetime.now(timezone.utc).isoformat()})+'\n')
                print(json.dumps({'applied':len(already)+min(offset+50,len(planned)),'of':870}),flush=True)
        after=read_all(client)
        problems=[]
        for rid,prior in before.items():
            now=after.get(rid)
            if now is None or not fields_equal(prior,now,SOURCE): problems.append((rid,'Source changed'))
            if rid not in selected and not fields_equal(prior,now or {},DISTRIBUTION): problems.append((rid,'Unselected distribution changed'))
        for rid,approved in selected.items():
            row=after[rid];raw=row.get(JSON_FIELD);snapshot=json.loads(raw or '{}')
            assert snapshot.get('migrationId')==MIGRATION and snapshot['status']=='draft' and snapshot['revision']==1
            expected=projection(raw)
            assert all(row.get(k) is not None and D(row[k])==D(v) for k,v in expected.items())
            assert row['cr07a_distribucionestado']=='draft' and row['cr07a_distribucionrevision']==1
            assert D(row['cr07a_porcentajecloud'])==D(approved['cloud_pct']) and D(row['cr07a_porcentajecopiers'])==D(approved['copiers_pct'])
            assert snapshot['shares']==shares_for(approved,D(row['cr07a_totalantesdeiva']))
            assert sum(D(s['amount']) for s in snapshot['shares'])==D(row['cr07a_totalantesdeiva'])
        audits=list(client.records.list('cr07a_gastorevision',select=['cr07a_gastorevisionid','_cr07a_gastoref_value','cr07a_json','cr07a_estado'],filter=f"cr07a_autor eq '{AUTHOR}'"))
        lines=list(client.records.list('cr07a_gastodistribucion',select=['cr07a_gastodistribucionid','_cr07a_gastoref_value','_cr07a_centroref_value','cr07a_codigo','cr07a_porcentaje','cr07a_valor','cr07a_estado','cr07a_revision'],filter=f"cr07a_autor eq '{AUTHOR}'"))
        assert len(audits)==870 and {a['_cr07a_gastoref_value'] for a in audits}==set(selected)
        expected_lines={identifier(rid,'line-'+s['code']):(rid,s) for rid,r in selected.items() for s in shares_for(r,D(after[rid]['cr07a_totalantesdeiva']))}
        assert len(lines)==len(expected_lines)==945
        for line in lines:
            rid,share=expected_lines[line['cr07a_gastodistribucionid']]
            assert line['_cr07a_gastoref_value']==rid and not line.get('_cr07a_centroref_value')
            assert line['cr07a_codigo']==share['code'] and D(line['cr07a_porcentaje'])==D(share['percent']) and D(line['cr07a_valor'])==D(share['amount'])
            assert line['cr07a_estado']=='draft' and line['cr07a_revision']==1
        for audit in audits:
            rid=audit['_cr07a_gastoref_value']
            assert audit['cr07a_gastorevisionid']==identifier(rid,'audit') and audit['cr07a_json']==after[rid][JSON_FIELD]
        assert all(not after[rid].get(JSON_FIELD) and after[rid].get(REVIEW)==645250000 for rid in excluded)
        result={'applied':870,'pending_2026_unchanged':124,'all_expenses_read':len(after),'other_records_unchanged':len(before)-870,'drafts':870,'audit_entries':len(audits),'distribution_lines':len(lines),'pending_subdivisions':True,'source_money_unchanged':not problems,'problems':problems,'verified_at_utc':datetime.now(timezone.utc).isoformat()}
        saved(output/'verification.json',result)
        assert not problems, 'Readback detected differences outside the approved changes'
        print(json.dumps(result),flush=True)

if __name__=='__main__': main()
