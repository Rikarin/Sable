#!/usr/bin/env python3
"""Sable.Web's OpenAPI documents against the OpenAPI 3.1 schemas.

    python3 -I tools/conformance/openapi/fetch.py data/openapi
    python3 -I tools/conformance/openapi/run.py data/openapi

Each document answer.sb makes (of minimal APIs, controllers, every option)
must be valid against the schema of OpenAPI 3.1 documents ("schema") and
against the one that also holds each Schema Object to OpenAPI's JSON Schema
dialect ("schema-base"), validated by Sable.Serialize.Json's JsonSchema with
fetch.py's files as the documents their references name; and a control,
a document whose path parameter is not required, must not be."""

import json
import pathlib
import sys

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))
from common import Tally, ask, build, parser

DOCUMENTS = ["minimal", "controllers", "plain", "empty"]

# What must be invalid, so that a validator that finds nothing is found out.
CONTROLS = ["broken"]
SCHEMAS = ["schema", "schema-base"]


def main():
    arguments = parser(__doc__)
    arguments.add_argument("data", type=pathlib.Path, help="what fetch.py made")
    data = arguments.parse_args().data
    schemas = {}
    for path in sorted(data.glob("*.json")):
        schema = json.loads(path.read_text(encoding="utf-8"))
        schemas[path.stem] = schema
    if any(name not in schemas for name in SCHEMAS):
        sys.exit(f"{data} has not the schemas: run fetch.py first")
    by_id = {schema["$id"]: schema for schema in schemas.values()}
    cases = [(name, document) for name in SCHEMAS for document in DOCUMENTS + CONTROLS]
    requests = [json.dumps(by_id, ensure_ascii=True)] + [f"{schemas[name]['$id']} {document}" for name, document in cases]
    answers = ask(build(pathlib.Path(__file__).resolve().parent / "answer.sb"), requests)[1:]
    tally = Tally()
    for (name, document), answer in zip(cases, answers):
        wanted = "invalid" if document in CONTROLS else "valid"
        tally.check(name, answer.split(" ")[0] == wanted, f"{document}: {answer[:2000]}, not {wanted}")
    tally.finish()


if __name__ == "__main__":
    main()
