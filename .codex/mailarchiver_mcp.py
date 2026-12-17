"""Project-local adapter for the dedicated restricted Mail-Archiver SSE service."""
import json
from pathlib import Path
import re
import shlex
import subprocess
import sys

ROOT = Path(__file__).resolve().parents[2] / 'Olk15.IMAP'
REMOTE = r'''
import json, sys, urllib.request, re
base = "http://127.0.0.1:8432"
http = urllib.request.build_opener(urllib.request.ProxyHandler({}))
sse = http.open(base + "/sse",timeout=120)
def receive():
    for line in sse:
        if line.startswith(b"data: "):
            return line[6:].strip().decode()
    raise RuntimeError("MCP stream closed")
path = receive()
assert re.fullmatch(r"/messages/\?session_id=[a-fA-F0-9-]+",path)
def send(method,params,i=None):
    msg=dict(jsonrpc="2.0",method=method,params=params)
    if i is not None: msg["id"]=i
    req=urllib.request.Request(base+path,json.dumps(msg).encode(),{"Content-Type":"application/json"})
    with http.open(req,timeout=120) as res:
        assert res.status in (200,202)
    if i is not None:
        reply=json.loads(receive())
        assert reply["id"]==i
        return reply["result"]
send("initialize",dict(protocolVersion="2024-11-05",capabilities={},clientInfo=dict(name="olk15-test",version="1")),1)
send("notifications/initialized",{})
names=[t["name"] for t in send("tools/list",{},2)["tools"]]
if "execute_sql" not in names: raise RuntimeError("Missing execute_sql")
data=sys.stdin.read()
if not data: print("Mail-Archiver MCP ready")
else:
    result=send("tools/call",dict(name="execute_sql",arguments=dict(sql=data)),3)
    if result.get("isError"):
        text=str(result.get("content"))
        print(json.dumps({"error":"MCP query rejected","category":[s for s in ["permission denied","does not exist","syntax error","timeout","not allowed","read-only","restricted","connection refused"] if s in text.lower()]}))
    else: print(json.dumps(result["content"]))
'''
def connect(sql=''):
    p=subprocess.run(['ssh','-T','-o','BatchMode=yes','-o','StrictHostKeyChecking=yes',
                      '-o','ConnectTimeout=6','lvm@192.168.101.150','python3 -c '+shlex.quote(REMOTE)],
                     input=sql,text=True,capture_output=True,timeout=145)
    if p.returncode: raise RuntimeError('Mail-Archiver SSE handshake or request failed')
    return p.stdout.strip()

if __name__ == '__main__' and sys.argv[1:]==['--probe']:
    print(connect())
    sys.exit()

import ast

STATUS = """SELECT current_database() AS database_name, current_setting('transaction_read_only') AS read_only,
 current_user AS mcp_role, coalesce(has_table_privilege(to_regclass('public.olk15_test_hashes'),'SELECT'),false) AS test_view"""
def query(sql):
    response=json.loads(connect(sql))
    if not isinstance(response,list) or len(response)!=1:
        raise RuntimeError("Unexpected response from MailArchiver")
    text=response[0]["text"]
    if text.startswith("Error:"): raise RuntimeError("MailArchiver rejected query")
    return ast.literal_eval(text)

def verify():
    status=query(STATUS)[0]
    if status!={'database_name':'MailArchiver','read_only':'on','mcp_role':'mailreader','test_view':True}:
        return {'verified':False,'status':status}
    data=(ROOT/'.local/test-archive-v3.values').read_text()
    rows=data.split(',\n')
    if not rows or any(not re.fullmatch(r"\('[a-f0-9]{64}','[a-f0-9]{128}','[a-f0-9]{64}'\)",row) for row in rows):
        raise ValueError('Invalid reference')
    return query("""WITH expected(mid,body,parts) AS (VALUES """+data+"""),
     actual AS MATERIALIZED (SELECT * FROM public.olk15_test_hashes),
     ids AS (SELECT DISTINCT mid FROM expected)
     SELECT (SELECT count(*) FROM actual) AS stored_messages,
       (SELECT count(*) FROM ids) AS expected_ids,
       (SELECT count(*) FROM expected) AS source_variants,
       (SELECT count(*) FROM expected x WHERE NOT EXISTS
         (SELECT 1 FROM actual a WHERE a.mid=x.mid AND a.body=x.body AND a.parts=x.parts)) AS unrepresented_variants,
       (SELECT count(*)-count(DISTINCT mid) FROM actual) AS duplicate_ids,
       (SELECT coalesce(sum(part_count),0)::bigint FROM actual) AS stored_parts,
       (SELECT coalesce(sum(invalid_parts),0)::bigint FROM actual) AS invalid_parts,
       (SELECT count(*) FROM ids WHERE mid NOT IN (SELECT mid FROM actual)) AS missing_ids,
       count(*) FILTER(WHERE a.mid NOT IN (SELECT mid FROM ids)) AS unexpected_ids,
       count(*) FILTER(WHERE NOT EXISTS (SELECT 1 FROM expected x WHERE x.mid=a.mid AND x.body=a.body)) AS body_mismatches,
       count(*) FILTER(WHERE NOT EXISTS (SELECT 1 FROM expected x WHERE x.mid=a.mid AND x.parts=a.parts)) AS messages_with_part_mismatches,
       count(*) FILTER(WHERE EXISTS (SELECT 1 FROM expected x WHERE x.mid=a.mid AND x.body=a.body AND x.parts=a.parts)) AS fully_matched
     FROM actual a""")[0]

def handle(req):
    method=req.get("method")
    params=req.get("params",{})
    if method=="initialize":
        return dict(protocolVersion=params["protocolVersion"],capabilities={"tools":{}},
                    serverInfo=dict(name="mailarchiver-test",version="1.0"))
    if method=="ping": return {}
    if method=="tools/list":
        return dict(tools=[dict(name="verify_test_archive",description="Check MailArchiver read-only status and compare only the archive test account hashes.",
            inputSchema={"type":"object","properties":{},"additionalProperties":False},annotations={"readOnlyHint":True})])
    if method=="tools/call" and params.get("name")=="verify_test_archive" and not params.get("arguments"):
        return dict(content=[dict(type="text",text=json.dumps(verify()))])
    raise ValueError("Unsupported method")

if __name__=="__main__":
    for line in sys.stdin:
        req=json.loads(line)
        if "id" not in req: continue
        out=dict(jsonrpc="2.0",id=req["id"])
        try: out["result"]=handle(req)
        except Exception as exc: out["error"]=dict(code=-32603,message="MailArchiver verification failed: "+type(exc).__name__)
        print(json.dumps(out),flush=True)
