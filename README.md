# GPON Filler

**English** · [Español](README.es.md)

A Windows tray app that **keeps your GPON fiber upstream "awake"** to lower and stabilize latency. It sends a small, evenly spaced UDP stream (~1 Mbps) to **a server you own**, so the ISP's optical line terminal stops making you wait for an upstream transmission slot.

*The app UI follows the Windows language (English or Spanish) and can be changed in Settings → Language.*

## The problem

On GPON, all homes on a PON port share the upstream. The ISP's OLT hands out upstream slots with **DBA** (*Dynamic Bandwidth Allocation*). When your line is idle, the OLT polls your ONT less often, so every packet leaving your home waits 1-2 ms for its turn.

That is why **ping goes down while you download something and up when you're idle**: a download produces thousands of upstream TCP ACKs per second that keep your grants active. A game sends only 64-128 packets per second, which is not enough, so every game packet waits again.

## The fix

GPON Filler sends **2,000 UDP packets of 64 bytes per second** (~1 Mbps), evenly spaced (one every ~0.5 ms), to your own server, which silently drops them. The OLT keeps granting you slots and game packets go out immediately.

What matters is **not the amount of data but never leaving gaps longer than ~1 ms**. The same packets sent in bursts every 5 ms barely help.

## Measured results

Residential GPON line in Santiago, Chile, December 2026. Pings at 10 Hz, 30 s per phase; median / p90 in ms.

| Upstream filler (evenly spaced 64 B packets) | ISP's first router | Valve server in Santiago (CS2) |
|---|---|---|
| None | 2.66 / 2.96 | 3.35 / 4.74 |
| 250/s (0.13 Mbps) | 1.93 / 2.86 | 3.03 / 4.34 |
| 500/s (0.26 Mbps) | 1.62 / 2.63 | 2.66 / 4.15 |
| 1,000/s (0.5 Mbps) | 1.49 / 2.06 | 2.27 / 3.74 |
| **2,000/s (1 Mbps)** | **1.45 / 2.00** | **2.36 / 3.74** |
| 4,000/s (2 Mbps) | 1.47 / 1.95 | 2.13 / 3.37 |

- **With the app (.exe):** median to the ISP's first router **1.30-1.37 ms** (p90 1.73-2.11).
- **Measured from outside** (remote server → home router, not involving the PC): 3.25 → 1.81 ms. The gain is in the network, not the PC.
- **Game-like traffic** (UDP at 64 and 128 Hz): no gain. **Bursts** every 1.5-5 ms: partial gain (~0.5 ms).
- **In game:** CS2 and League of Legends went from 2 to 1 ms and Valorant sat at 2 ms, with much steadier latency (better hit registration).
- **Cost:** ~2% of one CPU thread, 1 Mbps upstream, zero packet loss.

The effect depends on how your ISP configures its OLT. Measure your own line before and after (see below).

## Requirements

- Windows 10/11 x64 with the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) (or the SDK to build).
- **A server you own** with a public IPv4 (a cheap VPS is fine) that drops one UDP port.
- A **GPON/XGS-PON** fiber line (DOCSIS cable has a similar effect, untested with this app).

## Install

```powershell
git clone https://github.com/Giaanc/gpon-filler
cd gpon-filler\src\GPONFiller
dotnet publish -c Release -o app
```

Copy the `app` folder to `C:\Program Files\GPONFiller\` and create a shortcut to `GPONFiller.exe`. Avoid running it from Desktop or Downloads: some anti-cheats (BattlEye) report processes running from those folders as telemetry.

### On your server

Nothing needs to listen. Just drop the port without replying (Linux with ufw):

```bash
sudo ufw deny 40000/udp
```

> Don't point the app at third-party servers or your ISP's routers: the traffic must end on something you own.

## Usage

- On first launch it asks for your server's **IP and UDP port**.
- **Left-click** the tray icon: pause/resume (green = active, grey = paused).
- **Right-click:** status and real packets/s, **Settings** (rate 1,000 or 2,000, change destination, language: automatic / English / Español), about, exit.
- It does not start with Windows. Open it to play, close it when done.
- Settings file: `%APPDATA%\GPONFiller\config.json`.

### Without the gaming PC

[`scripts/gpon_filler.py`](scripts/gpon_filler.py) does the same on anything with Python (Windows, Linux, a Raspberry Pi, an OpenWrt router). The grant wait applies to the whole ONT, so the filler works even from another device on your network.

```bash
python gpon_filler.py --host 203.0.113.10 --port 40000 --pps 2000
```

## Does it help on my line?

1. Find your ISP's first router: `tracert -d 1.1.1.1`, the first hop with a public IP.
2. Measure it with the app paused and then active, e.g. `psping -n 300 -i 0.1 <ip>` (Sysinternals) or PingPlotter.
3. If the median drops by ~1 ms or more and the graph flattens, your OLT behaves like this.

## FAQ

**Can anti-cheats ban me?** The app never opens or touches a game. It doesn't read memory, inject code, simulate keyboard or mouse, capture the screen, use drivers, require admin, or alter game traffic. Those are the things Vanguard, BattlEye, VAC, Easy Anti-Cheat, FACEIT and friends look for. None of them publishes an official allow-list, so there is no signed guarantee, but there is no documented mechanism that would flag it. Use at your own risk.

**Is it a lag switch?** No. A lag switch delays or drops game traffic for an advantage. This app doesn't touch that traffic; it just stops your line from waiting for slots, as if someone in your home were downloading something.

**Why UDP and not ping?** Routers often rate-limit ICMP, and a UDP stream to your server travels like normal traffic. The server drops it without replying.

**Why 2,000 and not 250 packets/s?** Gaps are what count. One packet every 4 ms gave a partial gain; one every ~1 ms or less reaches the floor. 1,000/s performs almost the same and can be selected in the menu.

**Does it cost anything?** ~1 Mbps upstream while active. Most VPS providers don't bill inbound traffic, and with `ufw deny` the server sends nothing back.

## References

- ITU-T [G.984.3](https://www.itu.int/rec/T-REC-G.984.3) (GPON, DBA), [G.Sup66](https://www.itu.int/rec/T-REC-G.Sup66) (DBA cycle latency), [G.Sup79](https://www.itu.int/rec/T-REC-G.Sup79) (latency in PON).
- Ciceri et al., [arXiv 2109.08989](https://arxiv.org/abs/2109.08989): at least one scheduling cycle, up to ~1 ms.
- CableLabs, [Low Latency DOCSIS](https://www.bobbriscoe.net/projects/latency/LLD_whitepaper_v1.pdf): the same problem on cable, solved with *Proactive Grant Service*.
- Player reports: [Blur Busters](https://forums.blurbusters.com/viewtopic.php?t=15401) (2026), [Glasfaserforum](https://www.glasfaserforum.de/forum/thread/2232-gpon-jitter-und-latenz-im-netz-der-dg/) (2024), [V2EX](https://v2ex.com/t/1113394) (2025), [OpenWrt](https://forum.openwrt.org/t/puzzling-sqm-behavior-with-both-fq-codel-and-cake/10407) (2018, cable).

## License

[MIT](LICENSE) © 2026 Giaanc
