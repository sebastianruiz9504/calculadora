"""Provision approved expense allocation schema/catalog/permissions in Digital Tech.

SDK owns records and lookup creation. Raw metadata is needed for organization
ownership, concurrency, precise decimals, long memo columns and option actions.
"""
import argparse
import json
import uuid
from pathlib import Path
import requests
from azure.identity import AzureCliCredential
from PowerPlatform.Dataverse.client import DataverseClient
from PowerPlatform.Dataverse.core.config import OperationContext

ORG = "https://orgc79ca19c.crm2.dynamics.com"
TENANT = "cab7ea42-4a21-4548-952f-fcde81f2bdd6"
SOLUTION = "CotizadorInternoCRM"
OPTION = 645250028
OUT = Path("outputs/expense-allocation-provision")
NAMES = {"101": "Cloud", "102": "Copiers", "103": "Boris", "104": "Servicios Profesionales", "105": "Hardware"}


def save(name, value):
    OUT.mkdir(parents=True, exist_ok=True)
    (OUT / (name + ".json")).write_text(json.dumps(value, ensure_ascii=True, indent=2, default=str), encoding="utf-8")


def plain(r):
    return {k: r[k] for k in r.keys()}


def label(value):
    return {"LocalizedLabels": [{"Label": value, "LanguageCode": 3082}]}


def column(name, title, kind="String", length=200):
    c = {"@odata.type": f"Microsoft.Dynamics.CRM.{kind}AttributeMetadata", "SchemaName": name,
         "DisplayName": label(title), "RequiredLevel": {"Value": "None"}}
    if kind in ["String", "Memo"]: c["MaxLength"] = length
    if kind == "Decimal": c.update(Precision=2, MinValue=-100000000000, MaxValue=100000000000)
    if kind == "Integer": c.update(MinValue=0, MaxValue=2147483647)
    if kind == "DateTime": c.update(Format="DateAndTime", DateTimeBehavior={"Value": "UserLocal"})
    return c


def main():
    global OUT
    parser = argparse.ArgumentParser()
    parser.add_argument("--apply", action="store_true")
    parser.add_argument("--centers-json", required=True)
    parser.add_argument("--expenses-json", required=True)
    parser.add_argument("--output", default=str(OUT))
    args = parser.parse_args()
    OUT = Path(args.output).resolve()
    credential = AzureCliCredential(tenant_id=TENANT)
    headers = {"Authorization": "Bearer " + credential.get_token(ORG + "/.default").token, "Accept": "application/json", "Content-Type": "application/json",
               "MSCRM.SolutionUniqueName": SOLUTION, "User-Agent": "app=dataverse-skills/1.16.0;skill=dv-metadata;agent=codex"}

    def api(method, path, body=None):
        r = requests.request(method, ORG + "/api/data/v9.2/" + path, headers=headers, json=body, timeout=120)
        if r.status_code == 404 and method == "GET": return None
        if not r.ok: raise RuntimeError(f"{method} {path}: {r.status_code} {r.text[:1800]}")
        return r.json() if r.content else {}

    tables = {
        "cr07a_gastodistribucion": ("Distribucion del gasto", [column("cr07a_porcentaje", "Porcentaje", "Decimal"), column("cr07a_valor", "Valor distribuido", "Decimal"), column("cr07a_revision", "Revision", "Integer"), column("cr07a_codigo", "Codigo centro", length=10), column("cr07a_autor", "Revisado por"), column("cr07a_estado", "Estado", length=30)]),
        "cr07a_gastoregla": ("Regla de distribucion de gastos", [column("cr07a_categoria", "Categoria", "Integer"), column("cr07a_nit", "NIT proveedor", length=40), column("cr07a_texto", "Concepto contiene", length=300), column("cr07a_desde", "Vigente desde", "DateTime"), column("cr07a_hasta", "Vigente hasta", "DateTime"), column("cr07a_prioridad", "Prioridad", "Integer"), column("cr07a_json", "Distribucion", "Memo", 30000)]),
        "cr07a_gastorevision": ("Revision de distribucion de gastos", [column("cr07a_tipo", "Tipo", length=30), column("cr07a_estado", "Estado", length=30), column("cr07a_autor", "Autor"), column("cr07a_json", "Detalle de la revision", "Memo", 100000), column("cr07a_revision", "Revision", "Integer")]),
    }
    with DataverseClient(ORG, credential, context=OperationContext(user_agent_context="app=dataverse-skills/1.16.0;skill=dv-metadata;agent=codex")) as client:
        sol = [plain(r) for r in client.records.list("solution", filter=f"uniquename eq '{SOLUTION}'", select=["solutionid", "_publisherid_value", "ismanaged"])]
        assert len(sol) == 1 and not sol[0]["ismanaged"]
        publisher = client.records.retrieve("publisher", sol[0]["_publisherid_value"], select=["customizationprefix"])
        assert publisher["customizationprefix"] == "cr07a"
        option_path = "EntityDefinitions(LogicalName='cr07a_empleado')/Attributes(LogicalName='cr07a_modulos')/Microsoft.Dynamics.CRM.MultiSelectPicklistAttributeMetadata?$expand=OptionSet,GlobalOptionSet"
        options = api("GET", option_path)
        save("module-options-before", options)
        option_set = options.get("GlobalOptionSet") or options["OptionSet"]
        matches = [o for o in option_set["Options"] if o["Value"] == OPTION]
        assert not matches or matches[0]["Label"]["UserLocalizedLabel"]["Label"] == "Distribucion de gastos"
        employees = [plain(r) for r in client.records.list("cr07a_empleado", select=["cr07a_empleadoid", "cr07a_nombrecompleto", "cr07a_correo", "cr07a_modulos", "_cr07a_usuario_value", "statecode"], filter="cr07a_correo eq 'dvargas@digitaltechcolombia.com' or cr07a_correo eq 'sruiz@digitaltechcolombia.com'")]
        save("permissions-before", employees)
        assert len(employees) == 2 and all(r["statecode"] == 0 for r in employees)
        print(json.dumps({"environment": ORG, "solution": SOLUTION, "option": OPTION, "employees": [{"name": r["cr07a_nombrecompleto"], "email": r["cr07a_correo"]} for r in employees], "apply": args.apply}), flush=True)
        if not args.apply: return
        for table, (title, attrs) in tables.items():
            meta = api("GET", f"EntityDefinitions(LogicalName='{table}')?$select=MetadataId,EntitySetName")
            if not meta:
                primary = column("cr07a_name", title, length=200)
                primary["IsPrimaryName"] = True
                api("POST", "EntityDefinitions", {"@odata.type": "Microsoft.Dynamics.CRM.EntityMetadata", "SchemaName": table, "EntitySetName": table + "s", "DisplayName": label(title), "DisplayCollectionName": label(title + "s"), "OwnershipType": "OrganizationOwned", "HasActivities": False, "HasNotes": False, "IsActivity": False, "IsOptimisticConcurrencyEnabled": True, "PrimaryNameAttribute": "cr07a_name", "Attributes": [primary] + attrs})
                print("Created " + table, flush=True)
        for table, field, target, title in [("cr07a_gastodistribucion", "cr07a_GastoRef", "cr07a_gastodelaempresa", "Gasto"), ("cr07a_gastodistribucion", "cr07a_CentroRef", "cr07a_centrodecosto", "Centro de costo"), ("cr07a_gastorevision", "cr07a_GastoRef", "cr07a_gastodelaempresa", "Gasto")]:
            columns = client.tables.list_columns(table)
            if field.lower() not in {c["LogicalName"] for c in columns}:
                client.tables.create_lookup_field(table, field, target, display_name=title, required=False, cascade_delete="Restrict", solution=SOLUTION, language_code=3082)
        cols = [column("cr07a_distribucionestado", "Estado de distribucion", length=30), column("cr07a_distribucionrevision", "Revision de distribucion", "Integer"), column("cr07a_distribucionjson", "Distribucion vigente", "Memo", 100000)]
        for c in cols:
            path = "EntityDefinitions(LogicalName='cr07a_gastodelaempresa')/Attributes"
            if not api("GET", path + f"(LogicalName='{c['SchemaName']}')?$select=MetadataId"):
                api("POST", path, c)
            meta = api("GET", path + f"(LogicalName='{c['SchemaName']}')?$select=MetadataId")
            api("POST", "AddSolutionComponent", {"ComponentId": meta["MetadataId"], "ComponentType": 2, "SolutionUniqueName": SOLUTION, "AddRequiredComponents": False})
        if not matches:
            request = {"Value": OPTION, "Label": label("Distribucion de gastos"), "SolutionUniqueName": SOLUTION}
            if option_set.get("IsGlobal"): request["OptionSetName"] = option_set["Name"]
            else: request.update(EntityLogicalName="cr07a_empleado", AttributeLogicalName="cr07a_modulos")
            api("POST", "InsertOptionValue", request)
        for table in tables:
            meta = api("GET", f"EntityDefinitions(LogicalName='{table}')?$select=MetadataId,EntitySetName")
            api("POST", "AddSolutionComponent", {"ComponentId": meta["MetadataId"], "ComponentType": 1, "SolutionUniqueName": SOLUTION, "AddRequiredComponents": True})
        api("POST", "PublishXml", {"ParameterXml": "<importexportxml><entities>" + "".join(f"<entity>{t}</entity>" for t in [*tables, "cr07a_empleado", "cr07a_gastodelaempresa"]) + "</entities></importexportxml>"})
        centers = json.loads(Path(args.centers_json).read_text())
        assert len(centers) == 35 and all(r["active"] for r in centers)
        previous = [plain(r) for r in client.records.list("cr07a_centrodecosto", select=["cr07a_centrodecostoid", "cr07a_codigo", "cr07a_name", "cr07a_identificadorsiigo"])]
        save("centers-before", previous)
        by_code = {r["cr07a_codigo"]: r for r in previous}
        for r in centers:
            data = {"cr07a_codigo": r["code"], "cr07a_name": NAMES[r["code"][:3]] + " - " + r["name"], "cr07a_identificadorsiigo": r["id"]}
            if r["code"] in by_code:
                assert by_code[r["code"]]["cr07a_identificadorsiigo"] == r["id"]
                if by_code[r["code"]]["cr07a_name"] != data["cr07a_name"]:
                    client.records.update("cr07a_centrodecosto", by_code[r["code"]]["cr07a_centrodecostoid"], {"cr07a_name": data["cr07a_name"]})
            else: client.records.create("cr07a_centrodecosto", data)
        for r in employees:
            values = {int(n.strip()) for n in str(r.get("cr07a_modulos") or "").split(",") if n.strip()}
            values.add(OPTION)
            client.records.update("cr07a_empleado", r["cr07a_empleadoid"], {"cr07a_modulos": ",".join(map(str, sorted(values)))})
        expenses = json.loads(Path(args.expenses_json).read_text())
        for provider in ["XCB de Colombia Limited Suc. Colombiana", "BR GLOBAL SAS", "NEXSYS DE COLOMBIA S.A.S."]:
            nits = {"".join(c for c in str(r.get("cr07a_nitemisor") or "") if c.isdigit()) for r in expenses if r.get("cr07a_nombreemisor") == provider}
            nits.discard("")
            assert len(nits) == 1, provider
            rid = str(uuid.uuid5(uuid.NAMESPACE_URL, "expense-allocation:license:" + provider))
            existing = list(client.records.list("cr07a_gastoregla", filter=f"cr07a_gastoreglaid eq {rid}", select=["cr07a_gastoreglaid"]))
            if not existing:
                client.records.create("cr07a_gastoregla", {"cr07a_gastoreglaid": rid, "cr07a_name": "Licenciamiento Cloud - " + provider, "cr07a_categoria": 645250010, "cr07a_nit": next(iter(nits)), "cr07a_prioridad": 100, "cr07a_json": json.dumps([{"code": "101-01", "percent": 100}])})
        verified = [plain(r) for r in client.records.list("cr07a_centrodecosto", select=["cr07a_centrodecostoid", "cr07a_codigo", "cr07a_name", "cr07a_identificadorsiigo"])]
        assert len(verified) == 35
        save("centers-after", verified)
        verified_permissions = [plain(client.records.retrieve("cr07a_empleado", r["cr07a_empleadoid"], select=["cr07a_modulos", "cr07a_correo"])) for r in employees]
        assert all(str(OPTION) in str(r["cr07a_modulos"]).split(",") for r in verified_permissions)
        save("permissions-after", verified_permissions)
        print(json.dumps({"centers": len(verified), "access_granted": [r["cr07a_correo"] for r in verified_permissions], "expense_records_changed": 0}), flush=True)


if __name__ == "__main__": main()
