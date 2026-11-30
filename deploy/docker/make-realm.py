#!/usr/bin/env python3
"""Writes realm/merchant-realm.json for Keycloak from the repository's merchant realm: the BFF client's address and secret are this installation's, the
development users are removed, and self-registration is switched on or off (RC_ALLOW_SIGNUP). Usage: make-realm.py <admin-url> <client-secret> <signup:true|false>"""
import json, pathlib, sys
admin_url, secret, signup = sys.argv[1].rstrip("/"), sys.argv[2], sys.argv[3] == "true"
src = pathlib.Path(__file__).resolve().parents[2] / "src/backend/dev/keycloak/merchant-realm.json"
text = src.read_text(encoding="utf-8").replace("http://127.0.0.1:3000", admin_url)
realm = json.loads(text)
realm["users"] = []
realm["registrationAllowed"] = signup
realm["verifyEmail"] = False          # no mail server in staging
for c in realm["clients"]:
    if c["clientId"] == "rc-bff-merchant":
        c["secret"] = secret
out = pathlib.Path(__file__).resolve().parent / "realm"
out.mkdir(exist_ok=True)
(out / "merchant-realm.json").write_text(json.dumps(realm, ensure_ascii=False, indent=2), encoding="utf-8")
print("realm written for", admin_url)
