"use client";

import React, { useEffect, useMemo, useRef, useState } from "react";
import * as maplibregl from "maplibre-gl";
import "maplibre-gl/dist/maplibre-gl.css";
import { Compass, Layers, LocateFixed } from "lucide-react";
import {
  HexCellStateDto,
  PoiStateDto,
  TransitVehicleStateDto,
} from "@/lib/pulseClient";

const MAP_STYLE_URL =
  "https://basemaps.cartocdn.com/gl/dark-matter-gl-style/style.json";
const FALLBACK_STYLE: maplibregl.StyleSpecification = {
  version: 8,
  sources: {},
  layers: [
    {
      id: "background",
      type: "background",
      paint: { "background-color": "#090B10" },
    },
  ],
};
const CURITIBA_CENTER: [number, number] = [-49.2733, -25.4284];
const INITIAL_ZOOM = 13.2;
const INITIAL_PITCH = 45;
const INITIAL_BEARING = -15;

function isValidCoord(lat: number, lon: number): boolean {
  return (
    Number.isFinite(lat) &&
    Number.isFinite(lon) &&
    lat >= -90 &&
    lat <= 90 &&
    lon >= -180 &&
    lon <= 180
  );
}

interface TacticalMapProps {
  hexCells: HexCellStateDto[];
  pois: PoiStateDto[];
  vehicles: TransitVehicleStateDto[];
  selectedPoiId: string | null;
  onSelectPoi: (poi: PoiStateDto) => void;
}

interface PoiMarkerRecord {
  marker: maplibregl.Marker;
  el: HTMLButtonElement;
  dotEl: HTMLSpanElement;
  waitEl: HTMLSpanElement;
  labelEl: HTMLSpanElement;
}

interface VehicleMarkerRecord {
  marker: maplibregl.Marker;
  el: HTMLDivElement;
  arrowEl: HTMLDivElement;
  badgeEl: HTMLSpanElement;
}

function toClosedLonLatRing(
  boundaryLatLon: [number, number][]
): [number, number][] {
  const ring: [number, number][] = boundaryLatLon.map(([lat, lon]) => [
    lon,
    lat,
  ]);
  if (ring.length > 0) {
    const first = ring[0];
    const last = ring[ring.length - 1];
    if (first[0] !== last[0] || first[1] !== last[1]) {
      ring.push([first[0], first[1]]);
    }
  }
  return ring;
}

type HexFeatureProperties = {
  hexId: string;
  queuePressure: number;
  rfShadowDensity: number;
  transitDelayFactor: number;
  forecastPressure15m: number;
  isSelected: boolean;
};

type HexPolygonFeature = {
  type: "Feature";
  properties: HexFeatureProperties;
  geometry: {
    type: "Polygon";
    coordinates: [number, number][][];
  };
};

type HexFeatureCollection = {
  type: "FeatureCollection";
  features: HexPolygonFeature[];
};

function buildHexGeoJson(
  hexCells: HexCellStateDto[],
  selectedHexId: string | null
): HexFeatureCollection {
  const features: HexPolygonFeature[] = [];

  for (const cell of hexCells) {
    if (!cell.boundaryLatLon || cell.boundaryLatLon.length < 3) continue;
    if (!cell.boundaryLatLon.every(([lat, lon]) => isValidCoord(lat, lon))) {
      continue;
    }
    const ring = toClosedLonLatRing(cell.boundaryLatLon);
    if (ring.length < 4) continue;

    const clampedPressure = Math.max(
      0,
      Math.min(1, Number.isFinite(cell.queuePressure) ? cell.queuePressure : 0)
    );

    features.push({
      type: "Feature",
      properties: {
        hexId: cell.hexId,
        queuePressure: clampedPressure,
        rfShadowDensity: cell.rfShadowDensity,
        transitDelayFactor: cell.transitDelayFactor,
        forecastPressure15m: cell.forecastPressure15m,
        isSelected: selectedHexId === cell.hexId,
      },
      geometry: {
        type: "Polygon",
        coordinates: [ring],
      },
    });
  }

  return {
    type: "FeatureCollection",
    features,
  };
}

function waitSeverityTheme(waitMinutes: number): {
  border: string;
  dot: string;
  text: string;
} {
  if (waitMinutes >= 14) {
    return {
      border: "border-red-500/80 bg-[#1A0D12]/95 shadow-[0_0_16px_rgba(239,68,68,0.45)]",
      dot: "bg-red-400",
      text: "text-red-300",
    };
  }
  if (waitMinutes >= 6) {
    return {
      border: "border-amber-500/80 bg-[#1A140B]/95 shadow-[0_0_14px_rgba(245,158,11,0.35)]",
      dot: "bg-amber-400",
      text: "text-amber-300",
    };
  }
  return {
    border: "border-cyan-500/75 bg-[#0A1620]/95 shadow-[0_0_14px_rgba(6,182,212,0.3)]",
    dot: "bg-cyan-400",
    text: "text-cyan-300",
  };
}

export default function TacticalMap({
  hexCells,
  pois,
  vehicles,
  selectedPoiId,
  onSelectPoi,
}: TacticalMapProps) {
  const containerRef = useRef<HTMLDivElement | null>(null);
  const mapRef = useRef<maplibregl.Map | null>(null);
  const styleReadyRef = useRef<boolean>(false);
  const destroyedRef = useRef<boolean>(false);

  const poiMarkersRef = useRef<Map<string, PoiMarkerRecord>>(new Map());
  const vehicleMarkersRef = useRef<Map<string, VehicleMarkerRecord>>(new Map());

  const latestHexCellsRef = useRef<HexCellStateDto[]>(hexCells);
  const latestPoisMapRef = useRef<Map<string, PoiStateDto>>(new Map());
  const onSelectPoiRef = useRef(onSelectPoi);

  const [hoveredHex, setHoveredHex] = useState<HexCellStateDto | null>(null);
  const [is3D, setIs3D] = useState<boolean>(true);
  const [mapError, setMapError] = useState<string | null>(null);
  const styleFallbackAppliedRef = useRef<boolean>(false);

  const selectedHexId = useMemo(() => {
    if (!selectedPoiId) return null;
    return pois.find((p) => p.id === selectedPoiId)?.hexId ?? null;
  }, [pois, selectedPoiId]);

  const latestSelectedHexIdRef = useRef<string | null>(selectedHexId);
  latestHexCellsRef.current = hexCells;
  latestSelectedHexIdRef.current = selectedHexId;
  onSelectPoiRef.current = onSelectPoi;

  useEffect(() => {
    const m = new Map<string, PoiStateDto>();
    for (const p of pois) {
      m.set(p.id, p);
    }
    latestPoisMapRef.current = m;
  }, [pois]);

  // Initialize MapLibre GL once
  useEffect(() => {
    const container = containerRef.current;
    if (!container) return;

    destroyedRef.current = false;
    styleReadyRef.current = false;
    styleFallbackAppliedRef.current = false;
    setMapError(null);

    let map: maplibregl.Map;
    try {
      map = new maplibregl.Map({
        container,
        style: MAP_STYLE_URL,
        center: CURITIBA_CENTER,
        zoom: INITIAL_ZOOM,
        pitch: INITIAL_PITCH,
        bearing: INITIAL_BEARING,
        canvasContextAttributes: { antialias: true },
      });

      map.addControl(
        new maplibregl.NavigationControl({ visualizePitch: true }),
        "bottom-right"
      );
    } catch (err) {
      setMapError(
        err instanceof Error
          ? err.message
          : "Contexto WebGL indisponível neste dispositivo."
      );
      return;
    }

    mapRef.current = map;

    const ensureLayers = () => {
      if (destroyedRef.current || !map.isStyleLoaded()) return;

      const geoJson = buildHexGeoJson(
        latestHexCellsRef.current,
        latestSelectedHexIdRef.current
      );

      const existingSource = map.getSource("tessera-hexes") as
        | maplibregl.GeoJSONSource
        | undefined;
      if (!existingSource) {
        map.addSource("tessera-hexes", {
          type: "geojson",
          data: geoJson,
        });
      } else {
        existingSource.setData(geoJson);
      }

      if (!map.getLayer("hex-extrusion")) {
        map.addLayer({
          id: "hex-extrusion",
          type: "fill-extrusion",
          source: "tessera-hexes",
          paint: {
            "fill-extrusion-color": [
              "interpolate",
              ["linear"],
              ["get", "queuePressure"],
              0.0,
              "#06B6D4",
              0.5,
              "#F59E0B",
              1.0,
              "#EF4444",
            ],
            "fill-extrusion-height": [
              "+",
              16,
              ["*", ["get", "queuePressure"], 380],
            ],
            "fill-extrusion-base": 0,
            "fill-extrusion-opacity": 0.62,
          },
        });
      }

      if (!map.getLayer("hex-outline")) {
        map.addLayer({
          id: "hex-outline",
          type: "line",
          source: "tessera-hexes",
          paint: {
            "line-color": [
              "interpolate",
              ["linear"],
              ["get", "queuePressure"],
              0.0,
              "#22D3EE",
              0.5,
              "#FBBF24",
              1.0,
              "#F87171",
            ],
            "line-width": 1.2,
            "line-opacity": 0.75,
          },
        });
      }

      if (!map.getLayer("hex-selected-outline")) {
        map.addLayer({
          id: "hex-selected-outline",
          type: "line",
          source: "tessera-hexes",
          filter: ["==", ["get", "isSelected"], true],
          paint: {
            "line-color": "#F8FAFC",
            "line-width": 3,
            "line-opacity": 0.95,
          },
        });
      }

      styleReadyRef.current = true;
    };

    map.on("style.load", ensureLayers);
    map.on("load", ensureLayers);
    map.on("error", () => {
      if (destroyedRef.current) return;
      if (!styleReadyRef.current && !styleFallbackAppliedRef.current) {
        styleFallbackAppliedRef.current = true;
        try {
          map.setStyle(FALLBACK_STYLE);
        } catch {
          setMapError("Falha ao carregar estilo cartográfico MapLibre.");
        }
      }
    });

    const canvas = map.getCanvas();
    const handleContextLost = (ev: Event) => {
      ev.preventDefault();
      if (!destroyedRef.current) {
        styleReadyRef.current = false;
        setMapError("Contexto WebGL perdido. Recarregue ou reabilite aceleração gráfica.");
      }
    };
    const handleContextRestored = () => {
      if (!destroyedRef.current) {
        setMapError(null);
        ensureLayers();
      }
    };
    canvas.addEventListener("webglcontextlost", handleContextLost);
    canvas.addEventListener("webglcontextrestored", handleContextRestored);

    map.on("mousemove", "hex-extrusion", (ev) => {
      if (destroyedRef.current) return;
      map.getCanvas().style.cursor = "crosshair";
      const feature = ev.features?.[0];
      const hexId = feature?.properties?.hexId as string | undefined;
      if (!hexId) {
        setHoveredHex(null);
        return;
      }
      const found = latestHexCellsRef.current.find((c) => c.hexId === hexId);
      setHoveredHex(found ?? null);
    });

    map.on("mouseleave", "hex-extrusion", () => {
      if (destroyedRef.current) return;
      map.getCanvas().style.cursor = "";
      setHoveredHex(null);
    });

    const poiMarkers = poiMarkersRef.current;
    const vehicleMarkers = vehicleMarkersRef.current;

    return () => {
      destroyedRef.current = true;
      styleReadyRef.current = false;

      canvas.removeEventListener("webglcontextlost", handleContextLost);
      canvas.removeEventListener("webglcontextrestored", handleContextRestored);

      poiMarkers.forEach(({ marker }) => marker.remove());
      poiMarkers.clear();

      vehicleMarkers.forEach(({ marker }) => marker.remove());
      vehicleMarkers.clear();

      map.remove();
      mapRef.current = null;
    };
  }, []);

  // Update 3D extruded hex cells smoothly
  useEffect(() => {
    const map = mapRef.current;
    if (!map || !styleReadyRef.current) return;
    const source = map.getSource("tessera-hexes") as
      | maplibregl.GeoJSONSource
      | undefined;
    if (source) {
      source.setData(buildHexGeoJson(hexCells, selectedHexId));
    }
  }, [hexCells, selectedHexId]);

  // Sync interactive POI wait badges
  useEffect(() => {
    const map = mapRef.current;
    if (!map || destroyedRef.current) return;

    const currentIds = new Set<string>();
    const existing = poiMarkersRef.current;

    for (const poi of pois) {
      if (!isValidCoord(poi.lat, poi.lon)) continue;
      currentIds.add(poi.id);
      const waitMin = Number.isFinite(poi.currentEstimate?.waitMinutes)
        ? poi.currentEstimate.waitMinutes
        : 0;
      const theme = waitSeverityTheme(waitMin);
      const isSelected = poi.id === selectedPoiId;

      let rec = existing.get(poi.id);
      if (!rec) {
        const el = document.createElement("button");
        el.type = "button";
        el.title = `${poi.name} (${poi.category})`;

        const dotEl = document.createElement("span");
        const waitEl = document.createElement("span");
        const labelEl = document.createElement("span");

        el.appendChild(dotEl);
        el.appendChild(waitEl);
        el.appendChild(labelEl);

        const poiId = poi.id;
        el.addEventListener("click", (e) => {
          e.stopPropagation();
          const latest = latestPoisMapRef.current.get(poiId);
          if (latest) {
            onSelectPoiRef.current(latest);
            if (isValidCoord(latest.lat, latest.lon)) {
              mapRef.current?.easeTo({
                center: [latest.lon, latest.lat],
                duration: 550,
              });
            }
          }
        });

        const marker = new maplibregl.Marker({
          element: el,
          anchor: "bottom",
        })
          .setLngLat([poi.lon, poi.lat])
          .addTo(map);

        rec = { marker, el, dotEl, waitEl, labelEl };
        existing.set(poi.id, rec);
      }

      rec.el.title = `${poi.name} (${poi.category})`;
      rec.marker.setLngLat([poi.lon, poi.lat]);
      rec.el.className = [
        "group flex items-center gap-1.5 rounded-full border px-2 py-0.5 text-[11px] font-mono transition-all duration-200 cursor-pointer backdrop-blur-md select-none",
        theme.border,
        isSelected
          ? "ring-2 ring-white/90 scale-110 z-20"
          : "hover:scale-105 z-10",
      ].join(" ");

      rec.dotEl.className = `h-1.5 w-1.5 rounded-full shrink-0 ${theme.dot} ${
        waitMin >= 14 ? "animate-pulse" : ""
      }`;
      rec.waitEl.className = `font-semibold tabular-nums ${theme.text}`;
      rec.waitEl.textContent = `${waitMin.toFixed(1)}m`;

      rec.labelEl.className = isSelected
        ? "max-w-[130px] truncate text-[10px] font-sans font-medium text-slate-100 pl-0.5"
        : "hidden group-hover:inline-block max-w-[130px] truncate text-[10px] font-sans font-medium text-slate-200 pl-0.5";
      rec.labelEl.textContent = poi.name;
    }

    existing.forEach((rec, id) => {
      if (!currentIds.has(id)) {
        rec.marker.remove();
        existing.delete(id);
      }
    });
  }, [pois, selectedPoiId]);

  // Sync live transit vehicle markers
  useEffect(() => {
    const map = mapRef.current;
    if (!map || destroyedRef.current) return;

    const currentIds = new Set<string>();
    const existing = vehicleMarkersRef.current;

    for (const v of vehicles) {
      if (!isValidCoord(v.lat, v.lon)) continue;
      currentIds.add(v.vehicleId);
      let rec = existing.get(v.vehicleId);

      if (!rec) {
        const el = document.createElement("div");
        el.className =
          "pointer-events-none flex items-center gap-1 rounded border border-slate-700/80 bg-[#090B10]/90 px-1.5 py-0.5 text-[10px] font-mono text-slate-100 shadow-lg backdrop-blur-sm";

        const arrowEl = document.createElement("div");
        arrowEl.className = "flex h-3 w-3 items-center justify-center";
        arrowEl.innerHTML =
          '<svg viewBox="0 0 12 12" class="h-3 w-3"><polygon points="6,1 11,10 6,8 1,10" fill="currentColor"/></svg>';

        const badgeEl = document.createElement("span");
        badgeEl.className = "tabular-nums font-medium tracking-tight";

        el.appendChild(arrowEl);
        el.appendChild(badgeEl);

        const marker = new maplibregl.Marker({
          element: el,
          anchor: "center",
        })
          .setLngLat([v.lon, v.lat])
          .addTo(map);

        rec = { marker, el, arrowEl, badgeEl };
        existing.set(v.vehicleId, rec);
      }

      rec.marker.setLngLat([v.lon, v.lat]);
      rec.arrowEl.style.color = v.colorHex || "#06B6D4";
      const safeBearing = Number.isFinite(v.bearing) ? v.bearing : 0;
      rec.arrowEl.style.transform = `rotate(${Math.round(safeBearing)}deg)`;
      rec.el.style.borderColor = `${v.colorHex || "#06B6D4"}88`;
      const occ = Math.round(
        Number.isFinite(v.occupancyPercent) ? v.occupancyPercent : 0
      );
      rec.badgeEl.textContent = `${v.routeId} ${occ}%`;
      rec.badgeEl.className =
        occ >= 85
          ? "tabular-nums font-semibold text-red-300"
          : "tabular-nums font-medium text-slate-200";
    }

    existing.forEach((rec, id) => {
      if (!currentIds.has(id)) {
        rec.marker.remove();
        existing.delete(id);
      }
    });
  }, [vehicles]);

  const handleResetView = () => {
    mapRef.current?.flyTo({
      center: CURITIBA_CENTER,
      zoom: INITIAL_ZOOM,
      pitch: is3D ? INITIAL_PITCH : 0,
      bearing: INITIAL_BEARING,
      duration: 750,
    });
  };

  const handleTogglePitch = () => {
    const next = !is3D;
    setIs3D(next);
    mapRef.current?.easeTo({
      pitch: next ? INITIAL_PITCH : 0,
      duration: 500,
    });
  };

  return (
    <div className="relative h-full w-full overflow-hidden bg-obsidian">
      <div ref={containerRef} className="h-full w-full" />

      {mapError && (
        <div className="absolute inset-0 z-20 flex items-center justify-center bg-obsidian/95 p-6 text-center">
          <div className="max-w-md rounded-lg border border-red-500/40 bg-tactical-panel p-4 font-mono text-xs text-red-200">
            <div className="font-semibold text-red-300">
              Viewport 3D MapLibre Indisponível
            </div>
            <p className="mt-1.5 text-[11px] text-slate-300">{mapError}</p>
          </div>
        </div>
      )}

      {/* Top-left tactical Hex Hover HUD */}
      {hoveredHex && (
        <div className="pointer-events-none absolute left-4 top-4 z-10 w-64 rounded-lg border border-tactical-border bg-tactical-panel/90 p-3 shadow-glow backdrop-blur-md">
          <div className="flex items-center justify-between border-b border-tactical-border/80 pb-1.5">
            <span className="font-mono text-xs font-semibold tracking-wider text-cyan-300">
              {hoveredHex.hexId}
            </span>
            <span className="rounded bg-slate-800/90 px-1.5 py-0.5 font-mono text-[10px] text-slate-300">
              H3-GRID
            </span>
          </div>
          <div className="mt-2 grid grid-cols-2 gap-2 font-mono text-[11px]">
            <div>
              <div className="text-[10px] text-slate-400">PRESSÃO FILA</div>
              <div className="font-semibold text-slate-100">
                {(hoveredHex.queuePressure * 100).toFixed(0)}%
              </div>
            </div>
            <div>
              <div className="text-[10px] text-slate-400">SOMBRA RF</div>
              <div className="font-semibold text-amber-300">
                {(hoveredHex.rfShadowDensity * 100).toFixed(0)}%
              </div>
            </div>
            <div>
              <div className="text-[10px] text-slate-400">ATRASO BUS</div>
              <div className="font-semibold text-slate-100">
                {hoveredHex.transitDelayFactor.toFixed(2)}x
              </div>
            </div>
            <div>
              <div className="text-[10px] text-slate-400">PREV. +15m</div>
              <div className="font-semibold text-cyan-300">
                {(hoveredHex.forecastPressure15m * 100).toFixed(0)}%
              </div>
            </div>
          </div>
        </div>
      )}

      {/* Bottom-left Map Controls & Thermal Legend */}
      <div className="absolute bottom-4 left-4 z-10 flex flex-col gap-2">
        <div className="flex items-center gap-1.5">
          <button
            type="button"
            onClick={handleResetView}
            className="flex items-center gap-1.5 rounded-md border border-tactical-border bg-tactical-panel/90 px-2.5 py-1.5 text-xs font-medium text-slate-200 backdrop-blur-md transition hover:border-cyan-500/60 hover:text-cyan-300"
          >
            <LocateFixed className="h-3.5 w-3.5 text-cyan-400" />
            <span>Curitiba Centro</span>
          </button>
          <button
            type="button"
            onClick={handleTogglePitch}
            className="flex items-center gap-1.5 rounded-md border border-tactical-border bg-tactical-panel/90 px-2.5 py-1.5 text-xs font-medium text-slate-200 backdrop-blur-md transition hover:border-cyan-500/60 hover:text-cyan-300"
          >
            <Layers className="h-3.5 w-3.5 text-cyan-400" />
            <span>{is3D ? "3D Extrusão" : "2D Topo"}</span>
          </button>
        </div>

        <div className="flex items-center gap-2.5 rounded-md border border-tactical-border bg-tactical-panel/90 px-3 py-1.5 text-[10px] font-mono text-slate-300 backdrop-blur-md">
          <Compass className="h-3.5 w-3.5 text-slate-400" />
          <span className="text-slate-400">PRESSÃO:</span>
          <span className="flex items-center gap-1">
            <span className="h-2 w-2 rounded-sm bg-[#06B6D4]" />
            Fluido
          </span>
          <span className="flex items-center gap-1">
            <span className="h-2 w-2 rounded-sm bg-[#F59E0B]" />
            Moderado
          </span>
          <span className="flex items-center gap-1">
            <span className="h-2 w-2 rounded-sm bg-[#EF4444]" />
            Crítico
          </span>
        </div>
      </div>
    </div>
  );
}
