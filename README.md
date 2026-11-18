# Tessera — Gêmeo Digital Urbano em Tempo Real

Gêmeo digital urbano centrado em Curitiba (`-25.4284, -49.2733`) para estimação em tempo real de filas, densidade de ocupação por sombra de RF e lotação de transporte coletivo, combinando **Processamento Digital de Sinais (DSP)**, **Processos Estocásticos**, **Grafos Espaço-Temporais**, **Geo-Indistinguibilidade** e **Provas Zero-Knowledge (Schnorr NIZK em NIST P-256)**.

---

## Arquitetura

```mermaid
flowchart LR
    Edge["Sensor de Campo Web / Simulador (960 Cidadãos, 8 Ônibus)"]
    Edge -->|"Planar Laplace (ε=0.025) + FFT 64-pt + Schnorr P-256"| API["ASP.NET Core 8 Minimal API + SignalR (/hubs/pulse)"]
    API -->|"Verificação NIZK + Anti-Replay (Nullifier/Época)"| Mesh["UrbanMeshActorSystem (37 Hexágonos)"]
    Mesh -->|"Radix-2 FFT + HMM 4 Estados + RF Shadow"| Filters["QueueParticleFilter (N=250) & BusDwellKalmanInverter"]
    Filters -->|"Laplaciano Normalizado + Chebyshev T0..T2 + RLS"| GNN["SpatioTemporalGraphEngine (+5/+10/+15 min)"]
    Mesh -->|"WAL + Dapper"| DB[("SQLite (tessera.db)")]
    API -->|"ReceiveCityUpdate (1 Hz)"| UI["Next.js 14 + MapLibre GL 3D"]
```

### Pilares Técnicos

- **Criptografia & Privacidade Diferencial** (`backend/Crypto/` & `web/src/lib/clientCryptoAndDsp.ts`)
  - **NIST P-256 (`secp256r1`) & Schnorr NIZK**: aritmética modular de curva elíptica sobre `BigInteger` (C#) e `BigInt` + Web Crypto `SHA-256` (TypeScript), com prevenção de ataques Sybil/replay via `nullifier_hash` por `epoch_bucket`.
  - **Geo-Indistinguibilidade**: mecanismo Planar Laplace implementado com resolução numérica do ramo negativo da função de Lambert $W_{-1}((u - 1)/e)$ via Newton-Raphson (8 iterações, $\epsilon = 0.025$).
- **Processamento de Sinais (DSP)** (`backend/SignalProcessing/`)
  - **Radix-2 FFT (64 pontos a 16 Hz, $\Delta f = 0.25\text{ Hz}$)**: remoção de gravidade por filtro passa-alta (`0.90`), janela de Hann, isolamento de banda de passos (`0.5–2.25 Hz`) vs. vibração de chassi (`3.5–7.5 Hz`), entropia espectral normalizada e *duty-cycle* de micro-passos.
  - **Classificador HMM Cinemático**: recursão *Forward* gaussiana sobre os estados `{Idle, Queueing, Walking, InTransit}`.
  - **Estimador de Sombra RF**: combinação logística de variância ($\sigma^2$) e curtose ($\kappa$) de amostras RSSI (dBm).
- **Motor Matemático & Malha de Atores** (`backend/MathEngine/` & `backend/Actors/`)
  - **Malha Hexagonal Geodésica**: 37 hexágonos (~450 m de raio cada) cobrindo a região central de Curitiba.
  - **Filtro de Partículas Bootstrap ($N = 250$)**: inferência de fila $M_t/M_t/c$ com cálculo de quantis `WaitP10` / `WaitP90` e *Systematic Resampling* quando $N_{\text{eff}} < 125$.
  - **Inversor Kalman de Parada (`BusDwellKalmanInverter`)**: fusão 1D do tempo de embarque/desembarque ($T_{\text{dwell}}$) com telemetria embarcada e densidade RF (lotação estimada de `0%` a `130%`).
  - **Grafo Espaço-Temporal**: Laplaciano normalizado sobre os 37 hexágonos, filtros de Chebyshev ($T_0, T_1, T_2$) e atualização por Mínimos Quadrados Recursivos (RLS, $\lambda = 0.985$) para horizontes de `+5`, `+10` e `+15` minutos.
- **Persistência, Simulação & Frontend 3D**
  - **SQLite WAL + Dapper** (`backend/Data/SqliteCityStore.cs`): seed automático de **18 POIs reais de Curitiba** (hospitais, supermercados, cartórios, terminais e estações-tubo) e **8 veículos** em 4 linhas expressas (`L203`, `L500`, `L607`, `L020`).
  - **Simulador em Background** (`backend/Simulator/CitySimulationBackgroundService.cs`): tick de `1 s` simulando 960 cidadãos virtuais, 8 ônibus e injeção periódica de 1 prova Sybil adulterada a cada `10 s` para auditoria ao vivo.
  - **Dashboard Tático 3D** (`web/`): Next.js 14, Tailwind CSS e MapLibre GL (`fill-extrusion` 3D por pressão de fila), gaveta de inspeção com *Fan Chart* SVG (`P10–P90`), gatilhos de *Shockwave Urbano* e modal de Sensor de Campo com captura de acelerômetro / gerador sintético e espectro FFT em `<canvas>`.

---

## Estrutura do Projeto

```text
tessera/
├── .gitignore
├── README.md
├── docker-compose.yml
├── Tessera.sln
├── backend/
│   ├── Dockerfile
│   ├── Tessera.Api.csproj
│   ├── Program.cs
│   ├── Domain/Contracts.cs
│   ├── Crypto/{P256Curve,SchnorrNizkVerifier,GeoIndistinguishability}.cs
│   ├── SignalProcessing/{Radix2Fft,KinematicHmmClassifier,RfShadowEstimator}.cs
│   ├── MathEngine/{GeoHexGrid,QueueParticleFilter,BusDwellKalmanInverter,SpatioTemporalGraphEngine}.cs
│   ├── Actors/UrbanMeshActorSystem.cs
│   ├── Data/SqliteCityStore.cs
│   ├── Simulator/CitySimulationBackgroundService.cs
│   └── Hubs/UrbanPulseHub.cs
├── tests/
│   ├── Tessera.Tests.csproj
│   └── EngineTests.cs
└── web/
    ├── Dockerfile
    ├── package.json
    └── src/
        ├── lib/{clientCryptoAndDsp,pulseClient}.ts
        ├── components/{TacticalMap,PoiInspectorDrawer,FieldSensorModal}.tsx
        └── app/{globals.css,layout.tsx,page.tsx}
```

---

## Endpoints da API & SignalR

- `GET /health` — status e timestamp UTC do serviço.
- `GET /api/v1/city/bootstrap` — snapshot completo dos 37 hexágonos, 18 POIs, 8 veículos e auditoria ZK.
- `POST /api/v1/telemetry/ingest` — recebe `TelemetryPacketDto`, valida prova Schnorr P-256 + anti-replay no SQLite e atualiza a malha de atores.
- `POST /api/v1/simulation/shockwave` — injeta cenários urbanos (`Storm`, `BusFailure`, `HospitalSurge`) em um hexágono e vizinhos.
- `GET /api/v1/pois/{id}/history` — série histórica persistida em `queue_snapshots`.
- **SignalR Hub**: `/hubs/pulse` (evento broadcast `"ReceiveCityUpdate"` a cada tick; métodos invocáveis `RequestSnapshot`, `SubscribePoi(poiId)`, `UnsubscribePoi(poiId)`).

---

## Como Executar

### Pré-requisitos
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- [Node.js 20+](https://nodejs.org/) (ou Docker + Docker Compose)

### 1. Executar Localmente

**Backend (.NET 8 — porta `5080`):**
```bash
dotnet run --project backend/Tessera.Api.csproj
```

**Frontend (Next.js 14 — porta `3000`):**
```bash
cd web
npm install
npm run dev
```
> Por padrão, o frontend conecta-se a `http://localhost:5080` (configurável via variável `NEXT_PUBLIC_API_URL`).

### 2. Executar Testes Automatizados
```bash
dotnet test
```
A suíte `tests/EngineTests.cs` valida em xUnit: prova Schnorr P-256 válida/adulterada, raio estatístico do Planar Laplace, separação espectral na FFT Radix-2, classificação HMM (`Queueing` vs. `Walking`), convergência P10–P90 do `QueueParticleFilter` e previsões `+5/+10/+15 min` do `SpatioTemporalGraphEngine`.

### 3. Build de Produção do Frontend
```bash
cd web
npm install
npm run build
```

### 4. Executar via Docker Compose
```bash
docker compose up --build
```
- Backend disponível em `http://localhost:5080` (com volume persistente `tessera-sqlite-data` em `/data/tessera.db`).
- Frontend disponível em `http://localhost:3000`.
