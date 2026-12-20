"""
Relleno GPON (versión script): mantiene activa la subida de una fibra GPON para bajar la latencia.

Envía un flujo pequeño y parejo de paquetes UDP (64 bytes en IP) hacia un servidor TUYO, para que la
central del proveedor (OLT) no haga esperar turno a tu ONT. Sirve en Windows, Linux o un router con Python
(por ejemplo OpenWrt), así el equipo de juego puede quedar sin nada corriendo.

Uso:   python relleno_gpon.py --host 203.0.113.10                (2000 paquetes/s ~ 1 Mbps, puerto 40000)
       python relleno_gpon.py --host 203.0.113.10 --pps 1000 --port 40000
Se detiene con Ctrl+C.

En el servidor basta con descartar el puerto sin responder (Linux con ufw):  sudo ufw deny 40000/udp
No apuntes a servidores de terceros ni a routers de tu proveedor.
"""
import argparse, ipaddress, socket, sys, time

def main():
    ap = argparse.ArgumentParser(description="Relleno de subida para fibra GPON")
    ap.add_argument("--host", required=True, help="IPv4 de TU servidor (VPS)")
    ap.add_argument("--port", type=int, default=40000, help="puerto UDP de destino (por defecto 40000)")
    ap.add_argument("--pps", type=int, default=2000, help="paquetes por segundo (por defecto 2000)")
    a = ap.parse_args()
    try:
        ipaddress.IPv4Address(a.host)
    except ValueError:
        sys.exit("--host debe ser una IPv4 válida")

    dest = (a.host, a.port)
    tick = 0.0002            # en Windows sleep(0,2 ms) dura ~0,5 ms; en Linux es aún más preciso
    pkt = b"r" * 36          # 36 B de carga = 64 B en IP
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sent = 0
    t0 = last = time.perf_counter(); n_last = 0
    print(f"Relleno activo: {a.pps} paquetes/s hacia {a.host}:{a.port} (~{a.pps*64*8/1e6:.2f} Mbps). Ctrl+C para detener.", flush=True)
    try:
        while True:
            time.sleep(tick)
            now = time.perf_counter()
            due = int((now - t0) * a.pps) - sent
            for _ in range(max(0, min(due, a.pps // 50))):    # sin ráfagas tras un atraso
                try:
                    s.sendto(pkt, dest)
                except OSError:
                    pass
                sent += 1
            if now - last >= 10:
                print(f"  {time.strftime('%H:%M:%S')}  {(sent - n_last) / (now - last):6.0f} paquetes/s", flush=True)
                last, n_last = now, sent
    except KeyboardInterrupt:
        print(f"Detenido. {sent} paquetes enviados.")

if __name__ == "__main__":
    main()
