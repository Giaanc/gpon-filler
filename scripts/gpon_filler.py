"""
GPON Filler (script version): keeps a GPON fiber upstream active to lower and stabilize latency.

Sends a small, evenly spaced stream of UDP packets (64 bytes at the IP layer) to a server YOU own, so the
ISP's optical line terminal (OLT) keeps granting upstream slots to your ONT. Works on Windows, Linux or a
router with Python (e.g. OpenWrt), so the gaming PC can run nothing at all.

Usage:  python gpon_filler.py --host 203.0.113.10                 (2000 packets/s ~ 1 Mbps, port 40000)
        python gpon_filler.py --host 203.0.113.10 --pps 1000 --port 40000
Stop with Ctrl+C.

On the server, just drop the port without replying (Linux with ufw):  sudo ufw deny 40000/udp
Don't point it at third-party servers or your ISP's routers.
"""
import argparse, ipaddress, socket, sys, time

def main():
    ap = argparse.ArgumentParser(description="Upstream filler for GPON fiber")
    ap.add_argument("--host", required=True, help="IPv4 address of YOUR server (e.g. a VPS)")
    ap.add_argument("--port", type=int, default=40000, help="destination UDP port (default 40000)")
    ap.add_argument("--pps", type=int, default=2000, help="packets per second (default 2000)")
    a = ap.parse_args()
    try:
        ipaddress.IPv4Address(a.host)
    except ValueError:
        sys.exit("--host must be a valid IPv4 address")

    dest = (a.host, a.port)
    tick = 0.0002            # on Windows sleep(0.2 ms) lasts ~0.5 ms; on Linux it's even more precise
    pkt = b"f" * 36          # 36-byte payload = 64 bytes at the IP layer
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sent = 0
    t0 = last = time.perf_counter(); n_last = 0
    print(f"Filler active: {a.pps} packets/s to {a.host}:{a.port} (~{a.pps*64*8/1e6:.2f} Mbps). Ctrl+C to stop.", flush=True)
    try:
        while True:
            time.sleep(tick)
            now = time.perf_counter()
            due = int((now - t0) * a.pps) - sent
            for _ in range(max(0, min(due, a.pps // 50))):    # no bursts after a stall
                try:
                    s.sendto(pkt, dest)
                except OSError:
                    pass
                sent += 1
            if now - last >= 10:
                print(f"  {time.strftime('%H:%M:%S')}  {(sent - n_last) / (now - last):6.0f} packets/s", flush=True)
                last, n_last = now, sent
    except KeyboardInterrupt:
        print(f"Stopped. {sent} packets sent.")

if __name__ == "__main__":
    main()
