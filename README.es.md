# GPON Filler

[English](README.md) · **Español**

App de bandeja para Windows que **mantiene activa la subida de tu fibra GPON** para bajar la latencia y estabilizar el ping. Envía un flujo pequeño y parejo de paquetes UDP (~1 Mbps) hacia **un servidor tuyo**, y con eso la central del proveedor deja de hacerte esperar turno para subir datos.

*La interfaz sigue el idioma de Windows (inglés o español) y se puede cambiar en Configuración → Idioma.*

![icono](src/GPONFiller/app.ico)

## El problema

En una fibra GPON, todas las casas de un mismo puerto comparten la subida. La central del proveedor (OLT) reparte los turnos de subida con un algoritmo llamado **DBA** (*Dynamic Bandwidth Allocation*). Cuando tu línea está en reposo, la OLT te revisa con menos frecuencia, y cada paquete que sale de tu casa espera entre 1 y 2 ms hasta que le toca su turno.

Por eso pasa algo que parece absurdo: **el ping baja cuando estás descargando algo y sube cuando no haces nada**. Una descarga genera miles de confirmaciones TCP de subida por segundo, que mantienen tus turnos activos. Un juego, en cambio, manda solo 64-128 paquetes por segundo, y eso no alcanza: cada paquete del juego vuelve a esperar.

## La solución

GPON Filler envía **2.000 paquetes UDP de 64 bytes por segundo** (~1 Mbps), repartidos de forma pareja (uno cada ~0,5 ms), hacia un servidor tuyo que los descarta. La OLT te sigue dando turnos todo el tiempo y los paquetes del juego salen de inmediato.

Lo importante **no es la cantidad de datos, sino que no haya pausas de más de ~1 ms**. Mandar lo mismo en ráfagas cada 5 ms casi no sirve.

## Resultados medidos

Fibra GPON residencial en Santiago de Chile, diciembre de 2026. Pings a 10 Hz, 30 s por fase; mediana / p90 en ms.

| Relleno de subida (paquetes de 64 B parejos) | Primer router del proveedor | Servidor de Valve en Santiago (CS2) |
|---|---|---|
| Sin relleno | 2,66 / 2,96 | 3,35 / 4,74 |
| 250 por segundo (0,13 Mbps) | 1,93 / 2,86 | 3,03 / 4,34 |
| 500 por segundo (0,26 Mbps) | 1,62 / 2,63 | 2,66 / 4,15 |
| 1.000 por segundo (0,5 Mbps) | 1,49 / 2,06 | 2,27 / 3,74 |
| **2.000 por segundo (1 Mbps)** | **1,45 / 2,00** | **2,36 / 3,74** |
| 4.000 por segundo (2 Mbps) | 1,47 / 1,95 | 2,13 / 3,37 |

- **Con la app (.exe):** mediana al primer router del proveedor de **1,30-1,37 ms** (p90 1,73-2,11).
- **Medido desde fuera** (desde un servidor remoto hacia el router de la casa, sin pasar por el PC): 3,25 → 1,81 ms. La mejora es de la red, no del PC.
- **Tráfico tipo juego** (UDP a 64 y 128 Hz): sin mejora. **Ráfagas** cada 1,5-5 ms: mejora parcial (~0,5 ms).
- **En los juegos:** CS2 y League of Legends pasaron de 2 a 1 ms, y Valorant quedó en 2 ms, con la latencia mucho más estable (mejor registro de impactos).
- **Costo:** ~2 % de un hilo de CPU, 1 Mbps de subida, 0 pérdida de paquetes.

El efecto depende de cómo tu proveedor configure su OLT. Mídelo en tu línea antes y después (ver abajo).

## Requisitos

- Windows 10/11 x64 con [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) (o el SDK para compilar).
- **Un servidor propio** con IPv4 pública (un VPS barato sirve) que descarte un puerto UDP.
- Una conexión de fibra **GPON/XGS-PON** (en cable DOCSIS existe un efecto parecido, sin probar con esta app).

## Instalación

```powershell
git clone https://github.com/Giaanc/gpon-filler
cd gpon-filler\src\GPONFiller
dotnet publish -c Release -o app
```

Copia la carpeta `app` a `C:\Program Files\GPONFiller\` y crea un acceso directo a `GPONFiller.exe`. Mejor fuera del Escritorio y de Descargas: algunos antitrampas (BattlEye) reportan como telemetría los procesos que corren desde esas carpetas.

### En tu servidor

No hace falta ningún programa escuchando. Basta con descartar el puerto sin responder (Linux con ufw):

```bash
sudo ufw deny 40000/udp
```

> No apuntes la app a servidores de terceros ni a routers de tu proveedor: el tráfico tiene que terminar en algo tuyo.

## Uso

- Al abrirla por primera vez pide la **IP y el puerto UDP** de tu servidor.
- **Clic izquierdo** en el ícono: pausar o reanudar (verde = activo, gris = pausado).
- **Clic derecho:** estado y paquetes por segundo reales, **Configuración** (ritmo 1.000 o 2.000, cambiar destino, idioma: automático / English / Español), acerca de, salir.
- No se inicia sola con Windows. Ábrela al jugar y ciérrala al terminar.
- Configuración: `%APPDATA%\GPONFiller\config.json`.

### Alternativa sin el PC de juego

[`scripts/gpon_filler.py`](scripts/gpon_filler.py) hace lo mismo en cualquier equipo con Python (Windows, Linux, una Raspberry Pi, un router con OpenWrt). La espera de turno es de toda la ONT, así que el relleno sirve aunque corra en otro equipo de la casa.

```bash
python gpon_filler.py --host 203.0.113.10 --port 40000 --pps 2000
```

## Cómo saber si te sirve

1. Busca el primer router de tu proveedor: `tracert -d 1.1.1.1`. Es el primer salto con IP pública.
2. Mídelo con la app pausada y luego activa, por ejemplo con `psping -n 300 -i 0.1 <ip>` (Sysinternals) o PingPlotter.
3. Si la mediana baja ~1 ms o más y el gráfico queda plano, tu OLT tiene este comportamiento.

## Preguntas frecuentes

**¿Me pueden banear los antitrampas?** La app no abre ni toca ningún juego. No lee memoria, no inyecta código, no simula teclado ni mouse, no captura pantalla, no usa drivers, no pide administrador y no modifica el tráfico de los juegos. Esas son las cosas que vigilan Vanguard, BattlEye, VAC, Easy Anti-Cheat, FACEIT y compañía. Ninguno publica una lista oficial de programas permitidos, así que no hay garantía firmada, pero no existe un mecanismo documentado que la detecte. Úsala bajo tu responsabilidad.

**¿Es un "lag switch"?** No. Un lag switch retrasa o corta el tráfico del juego para sacar ventaja. Esta app no toca ese tráfico: solo hace que tu conexión deje de esperar turnos, igual que si alguien estuviera descargando algo en tu casa.

**¿Por qué UDP y no ping?** Los routers suelen limitar el ICMP, y un flujo UDP hacia tu servidor viaja como tráfico normal. Además, el servidor lo descarta sin responder.

**¿Por qué 2.000 y no 250 paquetes por segundo?** Porque lo que cuenta son los huecos entre paquetes. Con uno cada 4 ms la mejora fue parcial; desde uno cada ~1 ms se llega al piso. 1.000 por segundo rinde casi igual, y se elige en el menú.

**¿Cuesta algo?** ~1 Mbps de subida mientras está activa. En la mayoría de los VPS el tráfico de entrada no se cobra; con `ufw deny` el servidor no responde nada.

## Referencias

- ITU-T [G.984.3](https://www.itu.int/rec/T-REC-G.984.3) (GPON, DBA), [G.Sup66](https://www.itu.int/rec/T-REC-G.Sup66) (latencia del ciclo DBA) y [G.Sup79](https://www.itu.int/rec/T-REC-G.Sup79) (latencia en PON).
- Ciceri et al., [arXiv 2109.08989](https://arxiv.org/abs/2109.08989): al menos un ciclo de planificación, hasta ~1 ms.
- CableLabs, [Low Latency DOCSIS](https://www.bobbriscoe.net/projects/latency/LLD_whitepaper_v1.pdf): el mismo problema en cable, resuelto con *Proactive Grant Service*.
- Reportes de jugadores: [Blur Busters](https://forums.blurbusters.com/viewtopic.php?t=15401) (2026), [Glasfaserforum](https://www.glasfaserforum.de/forum/thread/2232-gpon-jitter-und-latenz-im-netz-der-dg/) (2024), [V2EX](https://v2ex.com/t/1113394) (2025), [OpenWrt](https://forum.openwrt.org/t/puzzling-sqm-behavior-with-both-fq-codel-and-cake/10407) (2018, cable).

## Licencia

[MIT](LICENSE) © 2026 Giaanc
