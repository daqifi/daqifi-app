"""A local stand-in for Sentry. Usage: standin.py PORT OUTDIR [CERT KEY]. Writes each envelope to OUTDIR."""
import gzip,http.server,json,pathlib,ssl,sys,threading,time
out=pathlib.Path(sys.argv[2]); out.mkdir(parents=True,exist_ok=True); n=[0]; lock=threading.Lock()
class H(http.server.BaseHTTPRequestHandler):
    protocol_version='HTTP/1.1'
    def do_POST(s):
        if s.headers.get('Transfer-Encoding','').lower()=='chunked':
            b=b''
            while (k:=int(s.rfile.readline().split(b';')[0],16)): b+=s.rfile.read(k); s.rfile.readline()
            s.rfile.readline()
        else: b=s.rfile.read(int(s.headers.get('Content-Length',0)))
        if s.headers.get('Content-Encoding')=='gzip': b=gzip.decompress(b)
        with lock: n[0]+=1; i=n[0]
        (out/f'{i:03}.env').write_bytes(b)
        lines=b.split(b'\n'); kinds=[]
        for l in lines:
            try: d=json.loads(l)
            except Exception: continue
            if not isinstance(d,dict): continue
            if 'exception' in d or 'logentry' in d:
                ex=(d.get('exception') or {}).get('values',[{}]); mech=ex[-1].get('mechanism',{})
                kinds.append(f"EVENT release={d.get('release')} env={d.get('environment')} {ex[-1].get('type')}: {str(ex[-1].get('value'))[:150]!r} handled={mech.get('handled')} frames={len((ex[-1].get('stacktrace') or {}).get('frames',[]))} extra={str(d.get('extra',{}).get('message'))[:120]!r}")
            elif 'sid' in d: kinds.append(f"SESSION init={d.get('init')} status={d.get('status')} errors={d.get('errors')}")
            elif 'discarded_events' in d: kinds.append(f"DISCARDED {d['discarded_events']}")
        print(time.strftime('%H:%M:%S'),s.headers.get('Host'),s.path,'|',' ; '.join(kinds),flush=True)
        r=b'{}'; s.send_response(200); s.send_header('Content-Type','application/json'); s.send_header('Content-Length',str(len(r))); s.end_headers(); s.wfile.write(r)
    def log_message(s,*a): pass
srv=http.server.ThreadingHTTPServer(('127.0.0.1',int(sys.argv[1])),H)
if len(sys.argv)>3:
    c=ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER); c.load_cert_chain(sys.argv[3],sys.argv[4]); srv.socket=c.wrap_socket(srv.socket,server_side=True)
srv.serve_forever()
