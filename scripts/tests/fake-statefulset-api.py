"""Stand-in Kubernetes API with one installed StatefulSet, so `helm template --dry-run=server` can exercise `lookup`.

Usage: fake-statefulset-api.py PORT_FILE STATEFULSET_NAME CHART_LABEL
"""
import json
import sys
from http.server import BaseHTTPRequestHandler, HTTPServer

port_file, name, chart_label = sys.argv[1:4]
resources = {"/api/v1": [("secrets", "Secret")], "/apis/apps/v1": [("statefulsets", "StatefulSet")]}
apps = {"name": "apps", "versions": [{"groupVersion": "apps/v1", "version": "v1"}],
        "preferredVersion": {"groupVersion": "apps/v1", "version": "v1"}}


class Handler(BaseHTTPRequestHandler):
    def do_GET(self):
        path = self.path.split("?")[0].rstrip("/")
        status, body = 200, None
        if path == "/version":
            body = {"major": "1", "minor": "33", "gitVersion": "v1.33.0"}
        elif path == "/api":
            body = {"kind": "APIVersions", "versions": ["v1"]}
        elif path == "/apis":
            body = {"kind": "APIGroupList", "groups": [apps]}
        elif path in resources:
            body = {"kind": "APIResourceList", "groupVersion": path.split("/", 2)[2],
                    "resources": [{"name": plural, "kind": kind, "namespaced": True, "verbs": ["get"]}
                                  for plural, kind in resources[path]]}
        elif path.endswith("/statefulsets/" + name):
            body = {"apiVersion": "apps/v1", "kind": "StatefulSet", "metadata": {"name": name},
                    "spec": {"volumeClaimTemplates": [
                        {"metadata": {"name": "data", "labels": {"helm.sh/chart": chart_label}}}]}}
        else:
            status, body = 404, {"kind": "Status", "apiVersion": "v1", "status": "Failure", "reason": "NotFound", "code": 404}
        payload = json.dumps(body).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(payload)))
        self.end_headers()
        self.wfile.write(payload)

    def log_message(self, *args):
        pass


server = HTTPServer(("127.0.0.1", 0), Handler)
with open(port_file, "w") as output:
    output.write(str(server.server_port))
server.serve_forever()
