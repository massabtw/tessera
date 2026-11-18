"use client";

import React, { useEffect, useMemo, useRef, useState } from "react";
import dynamic from "next/dynamic";
import {
  Activity,
  Bus,
  Clock,
  Cpu,
  Hexagon,
  Lock,
  Radio,
  ShieldAlert,
  ShieldCheck,
  Zap,
} from "lucide-react";
import FieldSensorModal from "@/components/FieldSensorModal";
import PoiInspectorDrawer from "@/components/PoiInspectorDrawer";
import {
  CityBootstrapDto,
  HubConnectionStatus,
  PoiStateDto,
  connectPulseHub,
  fetchBootstrap,
} from "@/lib/pulseClient";

const TacticalMap = dynamic(() => import("@/components/TacticalMap"), {
  ssr: false,
  loading: () => (
    <div className="flex h-full w-full items-center justify-center bg-obsidian font-mono text-xs text-cyan-400">
      Inicializando viewport 3D MapLibre...
    </div>
  ),
});

const EMPTY_CITY: CityBootstrapDto = {
  hexCells: [],
  pois: [],
  vehicles: [],
  cryptoAudit: {
    verifiedProofsCount: 0,
    rejectedSybilCount: 0,
    avgVerificationMs: 0,
    epsilonBudget: 0.025,
  },
};

function connectionBadge(status: HubConnectionStatus): {
  label: string;
  dotClass: string;
  pillClass: string;
} {
  switch (status) {
    case "connected":
      return {
        label: "SignalR Live",
        dotClass: "bg-emerald-400 animate-pulse",
        pillClass:
          "border-emerald-500/40 bg-emerald-950/40 text-emerald-300",
      };
    case "reconnecting":
      return {
        label: "Reconectando",
        dotClass: "bg-amber-400 animate-ping",
        pillClass: "border-amber-500/40 bg-amber-950/40 text-amber-300",
      };
    case "connecting":
      return {
        label: "Conectando",
        dotClass: "bg-cyan-400 animate-pulse",
        pillClass: "border-cyan-500/40 bg-cyan-950/40 text-cyan-300",
      };
    default:
      return {
        label: "Offline",
        dotClass: "bg-red-400",
        pillClass: "border-red-500/40 bg-red-950/40 text-red-300",
      };
  }
}

export default function TesseraDashboardPage() {
  const [city, setCity] = useState<CityBootstrapDto>(EMPTY_CITY);
  const [hubStatus, setHubStatus] =
    useState<HubConnectionStatus>("connecting");
  const [bootstrapError, setBootstrapError] = useState<string | null>(null);
  const [selectedPoiId, setSelectedPoiId] = useState<string | null>(null);
  const [sensorModalOpen, setSensorModalOpen] = useState<boolean>(false);
  const hasLiveSnapshotRef = useRef<boolean>(false);

  useEffect(() => {
    let active = true;
    const controller = new AbortController();

    fetchBootstrap(controller.signal)
      .then((initial) => {
        if (active && !hasLiveSnapshotRef.current) {
          setCity(initial);
          setBootstrapError(null);
        }
      })
      .catch((err) => {
        if (
          controller.signal.aborted ||
          (err instanceof DOMException && err.name === "AbortError")
        ) {
          return;
        }
        if (active) {
          setBootstrapError(
            err instanceof Error ? err.message : "Backend indisponível"
          );
        }
      });

    const disconnect = connectPulseHub(
      (snapshot) => {
        if (active) {
          hasLiveSnapshotRef.current = true;
          setCity(snapshot);
          setBootstrapError(null);
        }
      },
      (status) => {
        if (active) {
          setHubStatus(status);
        }
      }
    );

    return () => {
      active = false;
      controller.abort();
      disconnect();
    };
  }, []);

  const selectedPoi = useMemo(() => {
    if (!selectedPoiId) return null;
    return city.pois.find((p) => p.id === selectedPoiId) ?? null;
  }, [city.pois, selectedPoiId]);

  const selectedHex = useMemo(() => {
    if (!selectedPoi) return null;
    return city.hexCells.find((h) => h.hexId === selectedPoi.hexId) ?? null;
  }, [city.hexCells, selectedPoi]);

  const metrics = useMemo(() => {
    const activeHexes = city.hexCells.length;
    const avgWait =
      city.pois.length > 0
        ? city.pois.reduce(
            (acc, p) => acc + (p.currentEstimate?.waitMinutes ?? 0),
            0
          ) / city.pois.length
        : 0;
    const avgTransitLoad =
      city.vehicles.length > 0
        ? city.vehicles.reduce((acc, v) => acc + v.occupancyPercent, 0) /
          city.vehicles.length
        : 0;
    return { activeHexes, avgWait, avgTransitLoad };
  }, [city]);

  const topCongestedPois = useMemo(() => {
    return [...city.pois]
      .sort(
        (a, b) =>
          (b.currentEstimate?.waitMinutes ?? 0) -
          (a.currentEstimate?.waitMinutes ?? 0)
      )
      .slice(0, 4);
  }, [city.pois]);

  const badge = connectionBadge(hubStatus);

  const handleSelectPoi = (poi: PoiStateDto) => {
    setSelectedPoiId(poi.id);
  };

  return (
    <div className="flex h-screen w-screen flex-col overflow-hidden bg-obsidian text-slate-100">
      {/* Top Telemetry Bar */}
      <header className="z-30 flex h-14 shrink-0 items-center justify-between border-b border-tactical-border bg-tactical-panel/95 px-4 backdrop-blur-md">
        <div className="flex items-center gap-3">
          <div className="flex h-8 w-8 items-center justify-center rounded-lg border border-cyan-500/40 bg-cyan-500/10 shadow-glow">
            <Hexagon className="h-4 w-4 text-cyan-400" />
          </div>
          <div>
            <div className="flex items-center gap-2">
              <span className="font-mono text-sm font-bold tracking-widest text-slate-100">
                TESSERA
              </span>
              <span className="hidden rounded border border-tactical-border bg-tactical-surface px-1.5 py-0.5 font-mono text-[10px] text-cyan-300 sm:inline-block">
                CURITIBA · CWB-TWIN
              </span>
            </div>
            <p className="hidden text-[10px] text-slate-400 md:block">
              Malha de Filas Mₜ/Mₜ/c · Kalman Transit · Laplaciano Espaço-Temporal
            </p>
          </div>
        </div>

        {/* Center Live City KPIs */}
        <div className="hidden items-center gap-5 lg:flex">
          <div className="flex items-center gap-2">
            <Hexagon className="h-3.5 w-3.5 text-cyan-400" />
            <div className="font-mono text-xs">
              <span className="text-slate-400">HEX ATIVOS: </span>
              <span className="font-semibold tabular-nums text-slate-100">
                {metrics.activeHexes}
              </span>
            </div>
          </div>

          <div className="h-4 w-px bg-tactical-border" />

          <div className="flex items-center gap-2">
            <Clock className="h-3.5 w-3.5 text-amber-400" />
            <div className="font-mono text-xs">
              <span className="text-slate-400">ESPERA MÉDIA: </span>
              <span className="font-semibold tabular-nums text-amber-300">
                {metrics.avgWait.toFixed(1)} min
              </span>
            </div>
          </div>

          <div className="h-4 w-px bg-tactical-border" />

          <div className="flex items-center gap-2">
            <Bus className="h-3.5 w-3.5 text-cyan-400" />
            <div className="font-mono text-xs">
              <span className="text-slate-400">CARGA BIARTICULADA: </span>
              <span className="font-semibold tabular-nums text-slate-100">
                {metrics.avgTransitLoad.toFixed(0)}%
              </span>
            </div>
          </div>
        </div>

        {/* Right Controls: Connection Status + Field Sensor Trigger */}
        <div className="flex items-center gap-2.5">
          <div
            className={`flex items-center gap-1.5 rounded-full border px-2.5 py-1 font-mono text-[11px] ${badge.pillClass}`}
          >
            <span className={`h-2 w-2 rounded-full ${badge.dotClass}`} />
            <span>{badge.label}</span>
          </div>

          <button
            type="button"
            onClick={() => setSensorModalOpen(true)}
            className="flex items-center gap-1.5 rounded-md border border-cyan-500/60 bg-cyan-500/15 px-3 py-1.5 text-xs font-semibold text-cyan-200 shadow-glow transition hover:bg-cyan-500/25 hover:text-white"
          >
            <Cpu className="h-3.5 w-3.5 text-cyan-300" />
            <span>Sensor de Campo</span>
          </button>
        </div>
      </header>

      {/* Main 3D Tactical Viewport */}
      <main className="relative flex-1 overflow-hidden">
        <TacticalMap
          hexCells={city.hexCells}
          pois={city.pois}
          vehicles={city.vehicles}
          selectedPoiId={selectedPoiId}
          onSelectPoi={handleSelectPoi}
        />

        {/* Quick Top-Congestion Overlay (auto-hidden when inspector drawer is open) */}
        {!selectedPoi && topCongestedPois.length > 0 && (
          <div className="absolute right-4 top-4 z-10 hidden w-72 rounded-lg border border-tactical-border bg-tactical-panel/90 p-3 shadow-xl backdrop-blur-md md:block">
            <div className="flex items-center justify-between border-b border-tactical-border/80 pb-1.5">
              <div className="flex items-center gap-1.5 text-[11px] font-semibold uppercase tracking-wider text-slate-200">
                <Activity className="h-3.5 w-3.5 text-amber-400" />
                <span>Pontos Críticos (Tempo Real)</span>
              </div>
              <span className="font-mono text-[10px] text-slate-400">
                {city.pois.length} POIs
              </span>
            </div>
            <div className="mt-2 space-y-1.5">
              {topCongestedPois.map((poi) => {
                const wait = poi.currentEstimate?.waitMinutes ?? 0;
                const badgeColor =
                  wait >= 14
                    ? "text-red-300"
                    : wait >= 6
                      ? "text-amber-300"
                      : "text-cyan-300";
                return (
                  <button
                    key={poi.id}
                    type="button"
                    onClick={() => handleSelectPoi(poi)}
                    className="flex w-full items-center justify-between rounded border border-tactical-border/60 bg-obsidian/60 px-2.5 py-1.5 text-left transition hover:border-cyan-500/60 hover:bg-tactical-surface"
                  >
                    <div className="min-w-0 pr-2">
                      <div className="truncate text-xs font-medium text-slate-100">
                        {poi.name}
                      </div>
                      <div className="font-mono text-[10px] text-slate-400">
                        {poi.category} · {poi.hexId}
                      </div>
                    </div>
                    <span
                      className={`shrink-0 font-mono text-xs font-bold tabular-nums ${badgeColor}`}
                    >
                      {wait.toFixed(1)}m
                    </span>
                  </button>
                );
              })}
            </div>
          </div>
        )}

        {/* Backend connection notice if offline before first payload */}
        {bootstrapError && city.hexCells.length === 0 && (
          <div className="pointer-events-none absolute inset-x-0 top-4 z-20 flex justify-center px-4">
            <div className="flex items-center gap-2 rounded-md border border-amber-500/50 bg-amber-950/85 px-3.5 py-2 font-mono text-xs text-amber-200 backdrop-blur-md">
              <Radio className="h-3.5 w-3.5 animate-pulse text-amber-400" />
              <span>
                Aguardando API Tessera ({bootstrapError}) — reconexão automática ativa...
              </span>
            </div>
          </div>
        )}

        <PoiInspectorDrawer
          poi={selectedPoi}
          hexCell={selectedHex}
          onClose={() => setSelectedPoiId(null)}
          onShockwaveApplied={(snapshot) => {
            hasLiveSnapshotRef.current = true;
            setCity(snapshot);
          }}
        />
      </main>

      {/* Bottom Live Cryptographic Audit Footer */}
      <footer className="z-30 flex h-10 shrink-0 items-center justify-between border-t border-tactical-border bg-tactical-panel/95 px-4 font-mono text-[11px] backdrop-blur-md">
        <div className="flex flex-wrap items-center gap-4">
          <div className="flex items-center gap-1.5 text-emerald-300">
            <ShieldCheck className="h-3.5 w-3.5 text-emerald-400" />
            <span className="text-slate-400">SCHNORR P-256 VERIFICADAS:</span>
            <span className="font-semibold tabular-nums">
              {city.cryptoAudit.verifiedProofsCount.toLocaleString("pt-BR")}
            </span>
          </div>

          <div className="hidden h-3.5 w-px bg-tactical-border sm:block" />

          <div className="flex items-center gap-1.5 text-red-300">
            <ShieldAlert className="h-3.5 w-3.5 text-red-400" />
            <span className="text-slate-400">ATAQUES SYBIL BLOQUEADOS:</span>
            <span className="font-semibold tabular-nums">
              {city.cryptoAudit.rejectedSybilCount.toLocaleString("pt-BR")}
            </span>
          </div>

          <div className="hidden h-3.5 w-px bg-tactical-border md:block" />

          <div className="hidden items-center gap-1.5 text-cyan-300 md:flex">
            <Zap className="h-3.5 w-3.5 text-cyan-400" />
            <span className="text-slate-400">LATÊNCIA VERIF.:</span>
            <span className="font-semibold tabular-nums">
              {city.cryptoAudit.avgVerificationMs.toFixed(2)} ms
            </span>
          </div>
        </div>

        <div className="flex items-center gap-1.5 text-amber-300">
          <Lock className="h-3.5 w-3.5 text-amber-400" />
          <span className="hidden text-slate-400 sm:inline">
            GEO-INDISTINGUIBILIDADE ε:
          </span>
          <span className="font-semibold tabular-nums">
            ε = {(city.cryptoAudit.epsilonBudget || 0.025).toFixed(3)}
          </span>
        </div>
      </footer>

      <FieldSensorModal
        open={sensorModalOpen}
        onClose={() => setSensorModalOpen(false)}
        hexCells={city.hexCells}
        pois={city.pois}
        defaultHexId={selectedPoi?.hexId ?? null}
      />
    </div>
  );
}
