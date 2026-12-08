#!/usr/bin/env python3
"""Convert CustomResourceDefinitions to JSON schemas for kubeconform.

Usage: crd-jsonschema.py OUTPUT_DIR CRD_FILE...

Writes one file per served version, named {kind}_{version}.json (lower case),
matching the kubeconform schema location "{{ .ResourceKind }}_{{ .ResourceAPIVersion }}.json".
Objects that declare properties are closed (additionalProperties: false) unless they
preserve unknown fields, so that kubeconform -strict reports unknown keys.
"""

import json
import os
import sys

import yaml


def close_objects(schema):
    if isinstance(schema, dict):
        if (
            "properties" in schema
            and "additionalProperties" not in schema
            and not schema.get("x-kubernetes-preserve-unknown-fields")
        ):
            schema["additionalProperties"] = False
        for value in schema.values():
            close_objects(value)
    elif isinstance(schema, list):
        for value in schema:
            close_objects(value)
    return schema


def main():
    if len(sys.argv) < 3:
        sys.exit(__doc__)
    output_dir = sys.argv[1]
    os.makedirs(output_dir, exist_ok=True)
    for path in sys.argv[2:]:
        with open(path, encoding="utf-8") as file:
            for crd in yaml.safe_load_all(file):
                if not crd or crd.get("kind") != "CustomResourceDefinition":
                    continue
                kind = crd["spec"]["names"]["kind"]
                for version in crd["spec"]["versions"]:
                    schema = version["schema"]["openAPIV3Schema"]
                    properties = schema.setdefault("properties", {})
                    properties.pop("metadata", None)
                    close_objects(schema)
                    # Standard Kubernetes fields are validated loosely.
                    properties["apiVersion"] = {"type": "string"}
                    properties["kind"] = {"type": "string"}
                    properties["metadata"] = {"type": "object"}
                    name = f"{kind}_{version['name']}.json".lower()
                    with open(os.path.join(output_dir, name), "w", encoding="utf-8") as out:
                        json.dump(schema, out, indent=2)
                    print(f"{path}: wrote {name}")


if __name__ == "__main__":
    main()
