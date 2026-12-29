import frida
import sys
import time
import json

if len(sys.argv) < 3:
    print("usage: frida-hid-log.py <seconds> <pid> [pid...]")
    sys.exit(1)

seconds = int(sys.argv[1])
pids = [int(x) for x in sys.argv[2:]]

JS = r"""
const targets = ['HidD_SetFeature', 'HidD_SetOutputReport'];
for (const name of targets) {
    let addr;
    try { addr = Module.getExportByName('hid.dll', name); } catch (e) { continue; }
    Interceptor.attach(addr, {
        onEnter(args) {
            try {
                const len = args[2].toInt32();
                const buf = args[1];
                const n = Math.min(len, 64);
                const bytes = [];
                for (let i = 0; i < n; i++) {
                    bytes.push(buf.add(i).readU8().toString(16).padStart(2, '0'));
                }
                send({ fn: name, len: len, data: bytes.join(' ') });
            } catch (e) {
                send({ fn: name, error: e.message });
            }
        }
    });
    send({ hook: name, ok: true });
}
"""

device = frida.get_local_device()
sessions = []
for pid in pids:
    try:
        session = device.attach(pid)
        script = session.create_script(JS)
        script.on('message', lambda message, data, pid=pid: print(
            json.dumps({'pid': pid, 'payload': message.get('payload')}), flush=True))
        script.load()
        sessions.append(session)
        print(f"attached {pid}", flush=True)
    except Exception as exc:
        print(f"attach {pid} failed: {exc}", flush=True)

time.sleep(seconds)
for session in sessions:
    try:
        session.detach()
    except Exception:
        pass
print("done", flush=True)
