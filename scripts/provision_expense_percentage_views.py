"""Expense percentage projection, view/form refresh and ETag-protected backfill.

Records, forms and views use the official Python SDK. Advanced metadata and
conditional atomic batches use Web API because the SDK exposes neither precise
column configuration nor If-Match for its record-update method.
"""
import argparse
import json
import re
import uuid
import xml.etree.ElementTree as ET
from decimal import Decimal
from pathlib import Path

import requests
from azure.identity import AzureCliCredential
from PowerPlatform.Dataverse.client import DataverseClient
from PowerPlatform.Dataverse.core.config import OperationContext

ORG = "https://orgc79ca19c.crm2.dynamics.com"
TENANT = "cab7ea42-4a21-4548-952f-fcde81f2bdd6"
SOLUTION = "CotizadorInternoCRM"
TABLE = "cr07a_gastodelaempresa"
PK = TABLE + "id"
OLD = ["cr07a_cloud", "cr07a_copiers"]
FIELDS = {
    "101": ("cr07a_porcentajecloud", "Cloud (%)", 100),
    "102": ("cr07a_porcentajecopiers", "Copiers (%)", 105),
    "103": ("cr07a_porcentajeboris", "Boris (%)", 100),
    "104": ("cr07a_porcentajeserviciosprofesionales", "Servicios Profesionales (%)", 210),
    "105": ("cr07a_porcentajehardware", "Hardware (%)", 115),
}
REVIEW = "cr07a_distribucionrevisionestado"
STATES = {"pending": 645250000, "draft": 645250001, "confirmed": 645250002}
STATE_LABELS = {"pending": "Pendiente", "draft": "Borrador", "confirmed": "Confirmado"}
PROJECTION = [r[0] for r in FIELDS.values()] + [REVIEW]
JSON_FIELD = "cr07a_distribucionjson"
NOTE = "Los porcentajes se actualizan desde Distribución de gastos en la calculadora. Sin distribución guardada, los porcentajes permanecen vacíos."


def label(text):
    return {"LocalizedLabels": [{"Label": text, "LanguageCode": 3082}]}


def plain(row):
    result = {k: row[k] for k in row.keys()}
    if getattr(row, "etag", None):
        result["@odata.etag"] = row.etag
    return result


def projection(raw):
    result = {field: None for field in PROJECTION}
    result[REVIEW] = STATES["pending"]
    if not raw:
        return result
    snapshot = json.loads(raw, parse_float=Decimal)
    status = snapshot.get("status")
    if status not in ("draft", "confirmed"):
        raise ValueError("Unsupported allocation status")
    shares = snapshot.get("shares") or []
    seen, total = set(), Decimal(0)
    totals = {unit: Decimal(0) for unit in FIELDS}
    for share in shares:
        code = share.get("code", "")
        amount = Decimal(str(share["percent"]))
        valid_code = bool(re.fullmatch(r"10[1-5]-0[0-6]", code) or (status == "draft" and code in FIELDS))
        if not valid_code or code in seen or not amount.is_finite() or not 0 <= amount <= 100 or amount.quantize(Decimal(".01")) != amount:
            raise ValueError("Invalid allocation percentage or destination")
        seen.add(code)
        totals[code[:3]] += amount
        total += amount
    if total > 100 or (status == "confirmed" and total != 100):
        raise ValueError("Invalid total allocation percentage")
    result.update({FIELDS[unit][0]: float(value) for unit, value in totals.items()})
    result[REVIEW] = STATES[status]
    return result


def view_payload(row):
    layout = ET.fromstring(row["layoutxml"])
    grid_row = layout.find(".//row")
    fetch = ET.fromstring(row["fetchxml"])
    entity = fetch.find("entity")
    if grid_row is None or entity is None or entity.get("name") != TABLE:
        raise ValueError("Unexpected expense view template: " + row["name"])
    cells = list(grid_row)
    removed = OLD + PROJECTION
    positions = [i for i, cell in enumerate(cells) if cell.get("name") in removed]
    anchor = min(positions) if positions else next((i + 1 for i, cell in enumerate(cells) if cell.get("name") == "cr07a_categoria"), len(cells))
    for cell in cells:
        if cell.get("name") in removed:
            grid_row.remove(cell)
    for index, (field, _, width) in enumerate([*FIELDS.values(), (REVIEW, "Revisión de distribución", 165)]):
        grid_row.insert(anchor + index, ET.Element("cell", {"name": field, "width": str(width)}))
    for attribute in list(entity.findall("attribute")):
        if attribute.get("name") in removed:
            entity.remove(attribute)
    for field in PROJECTION:
        entity.append(ET.Element("attribute", {"name": field}))
    description = row.get("description") or ""
    if NOTE not in description:
        description = (description + "\n" + NOTE).strip()
    return {"layoutxml": ET.tostring(layout, encoding="unicode"), "fetchxml": ET.tostring(fetch, encoding="unicode"), "description": description}


def form_payload(row):
    form = ET.fromstring(row["formxml"])
    sections = form.find("./tabs/tab/columns/column/sections")
    if sections is None:
        raise ValueError("Unexpected expense main form: " + row["name"])
    # Remove the two obsolete display controls; underlying monetary fields remain intact.
    for cell_row in form.findall(".//row"):
        for cell in list(cell_row.findall("cell")):
            if any(c.get("datafieldname") in OLD for c in cell.iter("control")):
                cell_row.remove(cell)
    for parent in form.iter():
        for child in list(parent):
            if child.tag == "row" and not list(child):
                parent.remove(child)
            elif child.tag == "section" and child.get("name") == "expense_percentage_summary":
                parent.remove(child)
    section = ET.SubElement(sections, "section", {"id": "{" + str(uuid.uuid4()) + "}", "name": "expense_percentage_summary", "showlabel": "true", "showbar": "true", "IsUserDefined": "1", "layout": "varwidth", "columns": "2", "labelwidth": "210", "celllabelalignment": "Left", "celllabelposition": "Left"})
    labels = ET.SubElement(section, "labels")
    ET.SubElement(labels, "label", {"description": "Distribución por centro de costo · Calculadora", "languagecode": "3082"})
    rows = ET.SubElement(section, "rows")
    for field, title, _ in [*FIELDS.values(), (REVIEW, "Revisión de distribución", 165)]:
        cell = ET.SubElement(ET.SubElement(rows, "row"), "cell", {"id": "{" + str(uuid.uuid4()) + "}", "showlabel": "true"})
        labels = ET.SubElement(cell, "labels")
        ET.SubElement(labels, "label", {"description": title, "languagecode": "3082"})
        ET.SubElement(cell, "control", {"id": field, "datafieldname": field, "classid": "{3EF39988-22BB-4f0b-BBBE-64B5A3748AEE}" if field == REVIEW else "{C3EFE0C3-0EC6-42BE-8349-CBD9079DFD8E}", "disabled": "true"})
    return {"formxml": ET.tostring(form, encoding="unicode")}


class Migration:
    def __init__(self, output):
        self.output = Path(output).resolve()
        self.output.mkdir(parents=True, exist_ok=True)
        self.credential = AzureCliCredential(tenant_id=TENANT)
        self.context = OperationContext(user_agent_context="app=dataverse-skills/1.16.0;skill=dv-metadata;agent=codex")
        self.http = requests.Session()
        self.http.headers.update({"Accept": "application/json", "MSCRM.SolutionUniqueName": SOLUTION, "User-Agent": "app=dataverse-skills/1.16.0;skill=dv-metadata;agent=codex"})

    def save(self, name, obj):
        (self.output / (name + ".json")).write_text(json.dumps(obj, ensure_ascii=False, indent=2, default=str), encoding="utf-8")

    def api(self, method, path, body=None):
        self.http.headers["Authorization"] = "Bearer " + self.credential.get_token(ORG + "/.default").token
        response = self.http.request(method, ORG + "/api/data/v9.2/" + path, json=body, timeout=90)
        if response.status_code == 404 and method == "GET":
            return None
        if not response.ok:
            raise RuntimeError(f"Metadata {method}: HTTP {response.status_code}: {response.text[:1800]}")
        return response.json() if response.content else {}

    def guard(self, client):
        solutions = list(client.records.list("solution", filter=f"uniquename eq '{SOLUTION}'", select=["solutionid", "_publisherid_value", "ismanaged"]))
        assert len(solutions) == 1 and not solutions[0]["ismanaged"]
        publisher = client.records.retrieve("publisher", solutions[0]["_publisherid_value"], select=["customizationprefix"])
        assert publisher["customizationprefix"] == "cr07a"

    def schema(self, client, apply):
        views = [plain(r) for r in client.records.list("savedquery", filter=f"returnedtypecode eq '{TABLE}' and statecode eq 0 and (querytype eq 0 or querytype eq 1 or querytype eq 2)", select=["savedqueryid", "name", "querytype", "fetchxml", "layoutxml", "description"])]
        forms = [plain(r) for r in client.records.list("systemform", filter=f"objecttypecode eq '{TABLE}' and type eq 2 and formactivationstate eq 1", select=["formid", "name", "formxml"])]
        self.save("views-before", views)
        self.save("forms-before", forms)
        planned_views = [{"id": r["savedqueryid"], "name": r["name"], "payload": view_payload(r)} for r in views]
        planned_forms = [{"id": r["formid"], "name": r["name"], "payload": form_payload(r)} for r in forms]
        self.save("views-planned", planned_views)
        self.save("forms-planned", planned_forms)
        print(json.dumps({"environment": ORG, "solution": SOLUTION, "views": [r["name"] for r in views], "forms": [r["name"] for r in forms], "columns": PROJECTION, "apply": apply}), flush=True)
        if not apply:
            return
        for field, title, _ in FIELDS.values():
            path = f"EntityDefinitions(LogicalName='{TABLE}')/Attributes(LogicalName='{field}')"
            meta = self.api("GET", path + "?$select=MetadataId,AttributeType")
            if meta is None:
                self.api("POST", f"EntityDefinitions(LogicalName='{TABLE}')/Attributes", {"@odata.type": "Microsoft.Dynamics.CRM.DecimalAttributeMetadata", "SchemaName": field, "DisplayName": label(title), "Description": label("Porcentaje del gasto asignado a este centro, sumando sus subdivisiones. Se actualiza desde la calculadora."), "RequiredLevel": {"Value": "None"}, "Precision": 2, "MinValue": 0, "MaxValue": 100})
                meta = self.api("GET", path + "?$select=MetadataId,AttributeType")
            assert meta["AttributeType"] == "Decimal"
            self.api("POST", "AddSolutionComponent", {"ComponentId": meta["MetadataId"], "ComponentType": 2, "SolutionUniqueName": SOLUTION, "AddRequiredComponents": False})
        path = f"EntityDefinitions(LogicalName='{TABLE}')/Attributes(LogicalName='{REVIEW}')"
        meta = self.api("GET", path + "?$select=MetadataId,AttributeType")
        if meta is None:
            self.api("POST", f"EntityDefinitions(LogicalName='{TABLE}')/Attributes", {"@odata.type": "Microsoft.Dynamics.CRM.PicklistAttributeMetadata", "SchemaName": REVIEW, "DisplayName": label("Revisión de distribución"), "Description": label("Estado de la última distribución guardada en la calculadora."), "RequiredLevel": {"Value": "None"}, "DefaultFormValue": STATES["pending"], "OptionSet": {"IsGlobal": False, "OptionSetType": "Picklist", "Options": [{"Value": number, "Label": label(STATE_LABELS[status])} for status, number in STATES.items()]}})
            meta = self.api("GET", path + "?$select=MetadataId,AttributeType")
        assert meta["AttributeType"] == "Picklist"
        self.api("POST", "AddSolutionComponent", {"ComponentId": meta["MetadataId"], "ComponentType": 2, "SolutionUniqueName": SOLUTION, "AddRequiredComponents": False})
        for original, plan in zip(views, planned_views):
            current = client.records.retrieve("savedquery", plan["id"], select=["fetchxml", "layoutxml"])
            assert current["fetchxml"] == original["fetchxml"] and current["layoutxml"] == original["layoutxml"], "View changed while preparing"
            client.records.update("savedquery", plan["id"], plan["payload"])
            self.api("POST", "AddSolutionComponent", {"ComponentId": plan["id"], "ComponentType": 26, "SolutionUniqueName": SOLUTION, "AddRequiredComponents": False})
        for original, plan in zip(forms, planned_forms):
            current = client.records.retrieve("systemform", plan["id"], select=["formxml"])
            assert current["formxml"] == original["formxml"], "Form changed while preparing"
            client.records.update("systemform", plan["id"], plan["payload"])
            self.api("POST", "AddSolutionComponent", {"ComponentId": plan["id"], "ComponentType": 60, "SolutionUniqueName": SOLUTION, "AddRequiredComponents": False})
        self.api("POST", "PublishXml", {"ParameterXml": f"<importexportxml><entities><entity>{TABLE}</entity></entities></importexportxml>"})
        self.verify(client)

    def read_expenses(self, client, ids=None):
        fields = [PK, JSON_FIELD, "cr07a_distribucionrevision", "cr07a_distribucionestado", *PROJECTION]
        query = {"select": fields}
        if ids:
            query["filter"] = " or ".join(f"{PK} eq {rid}" for rid in ids)
        return [plain(r) for r in client.records.list(TABLE, **query)]

    def conditional_batch(self, rows):
        batch, changeset = "batch_" + uuid.uuid4().hex, "changeset_" + uuid.uuid4().hex
        lines = [f"--{batch}\r\nContent-Type: multipart/mixed; boundary={changeset}\r\n"]
        for i, row in enumerate(rows):
            etag = row.get("@odata.etag", "")
            if not re.fullmatch(r'W/"[0-9]+"', etag):
                raise ValueError("Missing ETag")
            body = json.dumps(projection(row.get(JSON_FIELD)), separators=(",", ":"))
            lines.append(f"--{changeset}\r\nContent-Type: application/http\r\nContent-Transfer-Encoding: binary\r\nContent-ID: {i+1}\r\n\r\nPATCH /api/data/v9.2/{TABLE}s({row[PK]}) HTTP/1.1\r\nContent-Type: application/json\r\nIf-Match: {etag}\r\n\r\n{body}")
        lines.append(f"--{changeset}--\r\n--{batch}--\r\n")
        self.http.headers["Authorization"] = "Bearer " + self.credential.get_token(ORG + "/.default").token
        response = self.http.post(ORG + "/api/data/v9.2/$batch", data="\r\n".join(lines).encode("utf-8"), headers={"Content-Type": "multipart/mixed; boundary=" + batch}, timeout=90)
        if "HTTP/1.1 412" in response.text:
            return False
        if not response.ok or re.search(r"HTTP/1\.1 [45]\d\d", response.text):
            raise RuntimeError("Conditional batch rejected: " + response.text[:1800])
        return True

    @staticmethod
    def differs(row):
        for field, value in projection(row.get(JSON_FIELD)).items():
            current = row.get(field)
            if current is None or value is None:
                if current != value:
                    return True
            elif Decimal(str(current)) != Decimal(str(value)):
                return True
        return False

    def backfill(self, client, apply):
        rows = self.read_expenses(client)
        self.save("projection-before", rows)
        pending = [row for row in rows if self.differs(row)]
        print(json.dumps({"expenses": len(rows), "projection_updates": len(pending), "saved_allocations": sum(bool(r.get(JSON_FIELD)) for r in rows), "apply": apply}), flush=True)
        if not apply:
            return
        for offset in range(0, len(pending), 100):
            group = pending[offset:offset + 100]
            for attempt in range(4):
                if not group or self.conditional_batch(group):
                    break
                group = [r for r in self.read_expenses(client, [r[PK] for r in group]) if self.differs(r)]
            else:
                raise RuntimeError("Concurrent changes persist; rerun projection reconciliation")
            print(json.dumps({"processed": min(offset + 100, len(pending)), "total": len(pending)}), flush=True)
        current = self.read_expenses(client)
        errors = [row[PK] for row in current if self.differs(row)]
        self.save("projection-verification", {"expenses": len(current), "mismatches": errors, "saved_allocations": sum(bool(r.get(JSON_FIELD)) for r in current), "pending": sum(not r.get(JSON_FIELD) for r in current)})
        assert not errors, "Projection differs from current saved distribution"
        print(json.dumps({"verified": len(current), "mismatches": 0}), flush=True)

    def verify(self, client):
        views = [plain(r) for r in client.records.list("savedquery", filter=f"returnedtypecode eq '{TABLE}' and statecode eq 0 and (querytype eq 0 or querytype eq 1 or querytype eq 2)", select=["savedqueryid", "name", "fetchxml", "layoutxml"])]
        result = []
        for row in views:
            cells = [c.get("name") for c in ET.fromstring(row["layoutxml"]).iter("cell")]
            attributes = [a.get("name") for a in ET.fromstring(row["fetchxml"]).find("entity").findall("attribute")]
            assert all(field in cells and field in attributes for field in PROJECTION)
            assert not any(field in cells for field in OLD)
            assert len(cells) == len(set(cells))
            result.append({"id": row["savedqueryid"], "name": row["name"], "columns": cells})
        forms = [plain(r) for r in client.records.list("systemform", filter=f"objecttypecode eq '{TABLE}' and type eq 2 and formactivationstate eq 1", select=["formid", "name", "formxml"])]
        for row in forms:
            controls = list(ET.fromstring(row["formxml"]).iter("control"))
            assert not any(c.get("datafieldname") in OLD for c in controls)
            assert all(any(c.get("datafieldname") == field and c.get("disabled") == "true" for c in controls) for field in PROJECTION)
        self.save("views-verified", result)
        self.save("forms-verified", [{"id": r["formid"], "name": r["name"], "summary_readonly": True} for r in forms])
        print(json.dumps({"views_verified": len(views), "forms_verified": len(forms)}), flush=True)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("mode", choices=["schema", "backfill", "verify"])
    parser.add_argument("--apply", action="store_true")
    parser.add_argument("--output", required=True)
    args = parser.parse_args()
    migration = Migration(args.output)
    with DataverseClient(ORG, migration.credential, context=migration.context) as client:
        migration.guard(client)
        if args.mode == "schema":
            migration.schema(client, args.apply)
        elif args.mode == "backfill":
            migration.backfill(client, args.apply)
        else:
            migration.verify(client)


if __name__ == "__main__":
    main()
