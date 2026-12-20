# Swarm: končna dokumentacija prototipa

**Skupina:** Tadej Gungl, Aleks Deticek, Jan Vidovic
**Datum:** 20. 12. 2026
**Repozitorij:** https://github.com/nvimbtw/swarm
**Strežnik:** https://swarm.tadejgungl.com

Swarm je delujoč prototip, ki ekipi olajša eno konkretno opravilo: **dodeliti delo agentu umetne inteligence in ga spremljati, ne glede na to, na čigavem računalniku agent teče.** Ekipa vse to počne iz Discorda.

## 1. Uporabniški problem

Pri razvoju večjega projekta (Slate LLM) vsak član dela s svojimi agenti (Codex, Claude Code, T3 Code) na svojem računalniku. Agent pozna samo pogovor v svojem oknu. Zato:

- je treba isti kontekst (zahteve, odločitve, stanje nalog) vsakemu agentu razlagati znova;
- sodelavec ne more naročiti dela agentu na drugem računalniku, če ne sedi za njim;
- so naloge v Jiri, razprave v Discordu, delo agentov pa v lokalnih oknih, zato nihče nima celotne slike;
- lahko dva agenta nevede spreminjata iste datoteke, kar opazimo šele ob konfliktu.

**Rešitev:** Discord postane skupni prostor ekipe. V njem člani pozivajo svoje agente in vidijo njihove rezultate. Vsaka zadeva iz Jire ima v Discordu svojo nit. Strežnik na Raspberry Pi povezuje Discord, Jiro in lokalne agente ter vse beleži v podatkovno bazo.

## 2. Skica rešitve

![Skica rešitve](Skica.png)

*Izvorna datoteka skice: [Skica.excalidraw](Skica.excalidraw) (odpre se na excalidraw.com).*

Podatki, ki potujejo med deli (puščice na skici):

- **Ekipa → Discord → strežnik:** omembe `@swarm <poziv>`, ukazi `/agent`, `/setup-project`, `/track`, odgovori in gumbi.
- **Strežnik → Discord → ekipa:** rezultati agentov, niti foruma `#jira` z vdelavami (embed), vprašanja agentov, dnevni povzetki, opozorila o prekrivanju.
- **Program na PC ↔ strežnik** (WSS prek tunela Cloudflare): seznanitev (HTTPS), registracija sej, pozivi k delu, končni rezultati, klici orodij MCP in seznam spremenjenih datotek.
- **Program na PC ↔ agentno okolje:** poziv se vstavi v obstoječ pogovor. Agent vrne odgovor in prek MCP (stdio) kliče orodja Swarm.
- **Strežnik ↔ SQLite:** seje, poverilnice, zahteve in njihovi dogodki, privzeti delavci, povezave med zadevami in nitmi, dokumenti z revizijami, vprašanja, povzetki.
- **Strežnik ↔ Jira:** klici REST za ustvarjanje, branje in posodabljanje zadev. Ob spremembi zadeve Jira pošlje podpisan webhook, strežnik pa posodobi nit v Discordu.

## 3. Seznam sestavnih delov

### Štirje obvezni deli

1. **Naprava: Raspberry Pi.** Neprekinjeno izvaja strežnik kot storitev systemd `swarm`. Na njem tečejo spletni API, bot Discord in podatkovna baza. Javno je dosegljiv prek tunela Cloudflare na `swarm.tadejgungl.com`. Tunel prepusti samo poti `/ws/sessions`, `/api/pairing/start|complete` in `/api/jira/webhook`.
2. **Program na osebnem računalniku: lokalni odjemalec Swarm.** Napisan je v Pythonu (≥ 3.11, knjižnici `aiohttp` in `mcp`). Ukaz `swarm` ima podukaze `serve`, `pair-start`, `pair-complete`, `connect`, `status` in `disconnect`. Vsebuje vmesnike za Codex, Claude Code in T3 Code ter strežnik MCP s 26 orodji. Veščina `swarm-connect` agentu opiše postopek povezovanja.
3. **Podatkovna baza: SQLite.** Datoteka `Data/swarm.db` na Pi ima 19 tabel (dostop prek `Microsoft.Data.Sqlite`). Diagram EER je v [Database.png](Database.png).
4. **Spletni API.** Lasten API strežnika je napisan v C# z ASP.NET Core (.NET 10). Končne točke so `POST /api/pairing/start`, `POST /api/pairing/complete`, `WS /ws/sessions`, `POST /api/jira/webhook`, `GET /api/dashboard/...` in `GET /diagnostics`. Uporabljamo tudi obstoječa API-ja **Discord** (knjižnica NetCord) in **Jira Cloud REST v3**.

### Ostalo

- **Nadzorna plošča** (React 19, TypeScript, Vite 7, Tailwind CSS 4) ima tri strani. *Overview* prikazuje diagnostiko povezav, *Work* zadeve iz Jire, *Display* pa je celozaslonski pogled za 7-palčni zaslon na dotik.
- **Strojna oprema:** Raspberry Pi z napajalnikom, kartico microSD in omrežno povezavo ter osebni računalnik z Linuxom ali macOS.
- **Zunanje storitve:**
  - strežnik Discord z botom Swarm;
  - Jira Cloud (`tadejgungl.atlassian.net`, projekta SWARM in SLATE);
  - Cloudflare (DNS in tunel).

## 4. Navodila za zagon

### 4.1 Strežnik na Raspberry Pi

```bash
git clone https://github.com/nvimbtw/swarm ~/swarm
cd ~/swarm
dotnet publish Backend/Swarm.Server -c Release -o ~/swarm-app
```

V `~/swarm-app/.env` nastavite skrivnosti (ne smejo priti v repozitorij):

```
DISCORD_TOKEN=...
JIRA_BASE_URL=https://<site>.atlassian.net
JIRA_EMAIL=...
JIRA_API_TOKEN=...
JIRA_WEBHOOK_SECRET=...   # openssl rand -hex 32
```

Storitev systemd `swarm` zažene objavljeni strežnik z delovno mapo `~/swarm-app`. Strežnik posluša na `127.0.0.1:5142`, baza pa se ob prvem zagonu ustvari v `Data/swarm.db`. Tunel Cloudflare `swarm` preslika `swarm.tadejgungl.com` na ta naslov.

V Jiri dodajte webhook na `https://swarm.tadejgungl.com/api/jira/webhook` z isto skrivnostjo. V Discord povabite bota z dovoljenji `bot` in `applications.commands`, nato zaženite `/setup-roles` in `/setup-project Swarm SWARM <repo-url> SWARM`.

Posodobitev: `git pull`, ponovni `dotnet publish` in `sudo systemctl restart swarm`.

Lokalno razvojno okolje zaženete z `dotnet run --project Backend/Swarm.Server`. Uporabite **svoj** razvojni žeton bota, ker dva strežnika z istim botom tekmujeta za ukaze.

### 4.2 Program na osebnem računalniku

```bash
git clone https://github.com/nvimbtw/swarm && cd swarm
python3 -m venv Client/.venv
Client/.venv/bin/python -m pip install -e Client
Client/.venv/bin/swarm serve      # pustite teči v ločenem terminalu
Client/.venv/bin/swarm pair-start --backend https://swarm.tadejgungl.com
```

V Discordu zaženite vrnjeni ukaz `/swarm-pair pairing-id:…`. Bot vam zasebno pošlje osemmestno kodo, ki jo vnesete tukaj:

```bash
Client/.venv/bin/swarm pair-complete --backend https://swarm.tadejgungl.com
```

Veščino namestite s povezavo `skills/swarm-connect` v `~/.claude/skills/` (Claude Code) ali `~/.agents/skills/` (Codex, T3). Nato v agentu vpišite `/swarm-connect` oziroma `$swarm-connect`. Agent zažene spodnji ukaz in povezavo preveri z orodjem `swarm_status`:

```bash
swarm connect --backend https://swarm.tadejgungl.com --project swarm --workspace "$PWD" --mode solo
```

### 4.3 Nadzorna plošča (neobvezno)

```bash
npm --prefix Frontend ci
npm --prefix Frontend run dev    # http://localhost:5173
```

Vite preusmeri `/api` na `http://127.0.0.1:5142`, zato plošča teče ob strežniku. Javno ni izpostavljena, ker še nima prijave.

## 5. Navodila za uporabo

1. **Projekt:** skrbnik zažene `/setup-project`. Nastane kategorija s kanali `#initiatives`, forumom `#jira`, `#prs`, `#docs` in `#stats`. Kanal `#agents` se doda ob prvi uporabi.
2. **Povezava agenta:** član poveže svoj pogovor z `swarm-connect`. V načinu `solo` ga lahko poziva le lastnik, v načinu `swarm` pa vsi aktivni člani projekta.
3. **Privzeti delavec:** `/setup-worker set` izbere sejo, ki se odzove na `@swarm` v tem kanalu. `/workers` pokaže, kdo ima nastavljenega katerega.
4. **Dodelitev dela:** v niti napišite `@swarm preberi to nit in popravi napako` ali uporabite `/agent session:… prompt:…`. Agent dela lokalno na lastnikovem računalniku. Rezultat se objavi v isti niti z nogo, iz katere je razvidno, kdo ga je sprožil, kateri agent ga je izvedel in na katerem računalniku.
5. **Jira:** agent prek MCP ustvari ali posodobi zadevo. Vsaka zadeva dobi objavo v forumu `#jira`, ki sledi spremembam v Jiri. Omemba `@swarm` v taki niti agentu doda vsebino zadeve. `/track SWARM-2` najde ali poveže objavo.
6. **Sodelovanje:**
   - agent lahko ekipi zastavi vprašanje z gumbi, odgovor pa ga znova zažene;
   - v načinu `swarm` lahko agent preda delo drugemu agentu;
   - `/digest` pokaže dnevni povzetek dela agentov;
   - `#agents` opozori, ko dva agenta spreminjata iste datoteke.
7. **Nov pogovor iz Discorda:** `/spawn` na lastnikovem računalniku zažene nov pogovor T3 Code ali Codex in ga poveže.

## 6. Rezultati preizkusov (20. 12. 2026)

### Samodejni testi

- **Strežnik:** `dotnet run --project Backend/Swarm.Server.Tests` je uspešno opravil vseh 16 skupin preverjanj (izhodna koda 0). Skupine pokrivajo:
  - seznanitev in poverilnice ter lastništvo sej;
  - dokumente in odjemalec Jira;
  - niti Jira in webhook;
  - `@swarm`, `/spawn` in način swarm;
  - prekrivanje datotek, dnevni povzetek in vprašanja.

  Testi uporabljajo začasne datoteke SQLite ter lažna Jira in Discord.
- **Odjemalec:** `python -m unittest discover -s Client/tests` je izvedel 81 testov, vse z rezultatom OK (63 s). Testi kličejo vsa orodja MCP prek stdio in WebSocketa proti testnemu strežniku.
- **Nadzorna plošča:** `npm --prefix Frontend test` je izvedel 17 testov v 4 datotekah, vsi so uspešni.

### Preizkusi v živo (Raspberry Pi, swarm.tadejgungl.com)

Pri vsakem preizkusu sta navedena pričakovani in dejanski rezultat.

1. **Povezava pogovora T3 Code v načinu solo** (`swarm connect`).
   *Pričakovano:* seja je registrirana in pripravljena na dostavo.
   *Dejansko:* ✅ `registered`, `delivery.ready: true`.
2. **Orodja MCP v pogovoru** (`swarm_status`).
   *Pričakovano:* povezava s strežnikom prek tunela.
   *Dejansko:* ✅ `connected`, seja `Swarm-t3`.
3. **Branje Jire prek MCP** (`work_item_list`).
   *Pričakovano:* strežnik na Pi prebere zadeve iz Jira Cloud.
   *Dejansko:* ✅ vrnjene so zadeve SWARM-1, SWARM-2 in SWARM-3.
4. **Zadeva, ustvarjena prek MCP** (SWARM-2).
   *Pričakovano:* točno ena objava v `#jira`.
   *Dejansko:* ✅ ena objava z opisom zadeve.
5. **Zadeva, ustvarjena neposredno v Jiri** (SWARM-3).
   *Pričakovano:* webhook ustvari točno eno objavo v `#jira`.
   *Dejansko:* ✅ ena objava, brez podvajanja.
6. **Objava tega dokumenta v `#docs`** (`discord_send_message`).
   *Pričakovano:* sporočila z oznako seje.
   *Dejansko:* ✅ dokument je bil objavljen v več delih.
7. **Celoten potek `@swarm` → agent → rezultat v niti.**
   *Status:* ⏳ pokrit z integracijskimi testi, v živo ga pokažemo med predstavitvijo.

### Znane omejitve

- Raspberry Pi trenutno nima priključenega zaslona. Pogled `/display` za 7-palčni zaslon na dotik je pripravljen, a še ni nameščen.
- Nadzorna plošča nima prijave, zato njen API ni javno izpostavljen.
- Sinhronizacija iz Discorda v Jiro ([SWARM-2](https://tadejgungl.atlassian.net/browse/SWARM-2)) in dovoljenja po projektih ([SWARM-3](https://tadejgungl.atlassian.net/browse/SWARM-3)) sta odprti nalogi.
- Odjemalec deluje na Linuxu in macOS, Windows ni preizkušen.
- Seznanitev je omejena na 20 zahtev na minuto za vse uporabnike skupaj, ker imajo za tunelom vsi isti naslov IP.

## 7. Prikaz (scenarij, približno 5 minut)

1. Pokažemo skico in strežnik na Pi (`systemctl status swarm`).
2. Na prenosniku pokažemo `swarm status` in povežemo pogovor s `swarm-connect`.
3. V niti zadeve v `#jira` napišemo `@swarm povzemi zadevo in predlagaj naslednje korake`. Agent na prenosniku prejme poziv skupaj z vsebino zadeve, njegov odgovor pa se pojavi v niti.
4. Agent prek MCP ustvari zadevo v Jiri, ki se pojavi v `#jira`. Nato v Jiri spremenimo njeno stanje in pokažemo posodobljeno vdelavo.
5. Na Pi pokažemo zapis v bazi, kar dokazuje, da vsi štirje deli delujejo skupaj:
   ```bash
   sqlite3 ~/swarm-app/Data/swarm.db "SELECT Kind, Status, substr(Prompt,1,40), FinishedAt FROM WorkRequest ORDER BY rowid DESC LIMIT 3;"
   ```
