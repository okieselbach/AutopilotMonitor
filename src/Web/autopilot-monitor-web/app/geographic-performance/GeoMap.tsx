"use client";

import { useEffect, useMemo } from "react";
import { MapContainer, TileLayer, CircleMarker, Marker, Tooltip, useMap } from "react-leaflet";
import { divIcon, type DivIcon } from "leaflet";
import "leaflet/dist/leaflet.css";
import { formatThroughput } from "@/lib/formatting";
import type { GlobalAverages, LocationMetrics } from "@/lib/generated/wire-types.generated";
import { CLOUD_PC_MARKER, bucketFilterAllows, type BucketFilter, type MapColorMode } from "./mapColorModes";
import { locationRowId, locationSelectionKey } from "./locationSelection";

interface GeoMapProps {
  locations: LocationMetrics[];
  /** Windows 365 Cloud PC locations (Azure regions): diamonds, coloured by the same mode. */
  cloudPcLocations: LocationMetrics[];
  globalAverages: GlobalAverages;
  /** Module-level object from MAP_COLOR_MODE_BY_ID; identity-stable across renders. */
  colorMode: MapColorMode;
  /** Legend selection; empty = every marker. Only marker rendering honours it (see below). */
  bucketFilter: BucketFilter;
  /** Hover key (locationSelectionKey) of the highlighted location. */
  selectedLocation: string | null;
  onLocationSelect: (key: string | null) => void;
}

const SELECTED_HEX = "#2563EB"; // blue-600, the "Blue ring = selected location" of the legend

function parseCoords(loc: string): [number, number] | null {
  if (!loc) return null;
  const parts = loc.split(",").map((s) => parseFloat(s.trim()));
  if (parts.length === 2 && !isNaN(parts[0]) && !isNaN(parts[1])) {
    return [parts[0], parts[1]];
  }
  return null;
}

function getMarkerRadius(sessionCount: number, maxSessions: number): number {
  if (maxSessions <= 0) return 8;
  const normalized = sessionCount / maxSessions;
  return Math.max(6, Math.min(25, 6 + normalized * 19));
}

// A CircleMarker cannot change shape, so Cloud PCs are HTML markers. Cached: a new icon object on
// every render makes Leaflet replace the marker element on every hover.
const cloudPcIcons = new Map<string, DivIcon>();

/**
 * Diamond a little inside the circle of the same session count: a Cloud PC region shares its
 * coordinates with an office in the same city, and that office's circle stays visible around it.
 */
function cloudPcIcon(radius: number, fillHex: string, selected: boolean): { icon: DivIcon; side: number } {
  const side = Math.round(radius * 1.25);
  const cacheKey = `${side}|${fillHex}|${selected}`;
  let icon = cloudPcIcons.get(cacheKey);
  if (!icon) {
    // Same opacities as the circles' fillOpacity (0.7, selected 0.9) as 8-digit hex.
    const fill = `${fillHex}${selected ? "E6" : "B3"}`;
    const border = selected ? `3px solid ${SELECTED_HEX}` : `2px solid ${CLOUD_PC_MARKER.outlineHex}`;
    icon = divIcon({
      className: "",
      iconSize: [side, side],
      html: `<span style="display:block;width:${side}px;height:${side}px;box-sizing:border-box;transform:rotate(45deg);background:${fill};border:${border}"></span>`,
    });
    cloudPcIcons.set(cacheKey, icon);
  }
  return { icon, side };
}

// Component to auto-fit bounds when locations change
function FitBounds({ locations }: { locations: { coords: [number, number] }[] }) {
  const map = useMap();

  useEffect(() => {
    if (locations.length === 0) return;
    const bounds = locations.map((l) => l.coords) as [number, number][];
    // animate: false applies the camera move synchronously. An animated move schedules a
    // deferred requestAnimationFrame/transitionend callback that reads the map pane's
    // _leaflet_pos; if the component unmounts (client-side navigation) before it fires, the
    // pane is already torn down and the callback throws "Cannot read properties of undefined
    // (reading '_leaflet_pos')". A synchronous move leaves no such dangling callback.
    if (bounds.length === 1) {
      map.setView(bounds[0], 6, { animate: false });
    } else {
      map.fitBounds(bounds, { padding: [30, 30], maxZoom: 10, animate: false });
    }
  }, [locations, map]);

  return null;
}

// Module-level so React keeps a stable component identity across renders.
function LocationTooltipBody({ loc, cloudPc }: { loc: LocationMetrics; cloudPc: boolean }) {
  return (
    <div className="text-xs">
      <div className="font-bold text-sm mb-1">{loc.locationKey}</div>
      {cloudPc && <div className="mb-1 font-medium text-sky-800">Windows 365 Cloud PCs · Azure region</div>}
      <div>
        <strong>Sessions:</strong> {loc.sessionCount}
        {loc.succeeded + loc.failed > 0 ? ` (${loc.successRate}% success)` : " (none finished yet)"}
      </div>
      <div>
        <strong>Avg Duration:</strong>{" "}
        {loc.avgDurationMinutes > 0 ? `${Math.round(loc.avgDurationMinutes)} min` : "no succeeded enrollment yet"}
      </div>
      {loc.medianApiLatencyMs > 0 && (
        <div><strong>API Latency:</strong> {Math.round(loc.medianApiLatencyMs)} ms</div>
      )}
      {loc.doSessionCount > 0 && (
        <div><strong>DO Peers:</strong> {loc.avgDoPercentPeerCaching}%</div>
      )}
      {loc.appLoadScore > 0 && (
        <div><strong>App-Load-Score:</strong> {Math.round(loc.appLoadScore)}</div>
      )}
      {loc.avgThroughputBytesPerSec > 0 && (
        <div><strong>Throughput:</strong> {formatThroughput(loc.avgThroughputBytesPerSec)}</div>
      )}
      {loc.isOutlier && (
        <div className="mt-1 font-bold text-red-600">
          {loc.outlierDirection === "slow" ? "Slow Outlier" : "Fast Outlier"}
        </div>
      )}
    </div>
  );
}

export default function GeoMap({
  locations,
  cloudPcLocations,
  globalAverages,
  colorMode,
  bucketFilter,
  selectedLocation,
  onLocationSelect,
}: GeoMapProps) {
  // Memoize so the derived array keeps a stable identity across re-renders. FitBounds' effect
  // depends on this list; a fresh array every render would re-run it (and re-fire the camera
  // move) on every parent re-render, not just when the location data actually changes.
  const mappableLocations = useMemo(() => {
    const toMappable = (list: LocationMetrics[], cloudPc: boolean) =>
      list.flatMap((loc) => {
        const coords = parseCoords(loc.loc);
        return coords ? [{ loc, coords, cloudPc, key: locationSelectionKey(loc.locationKey, cloudPc) }] : [];
      });
    return [...toMappable(locations, false), ...toMappable(cloudPcLocations, true)];
  }, [locations, cloudPcLocations]);

  if (mappableLocations.length === 0) {
    return (
      <div className="flex items-center justify-center h-full text-gray-500">
        No location coordinates available for map display.
      </div>
    );
  }

  // FitBounds and the radius scale stay on the full list on purpose: toggling a legend bucket
  // must not move the camera or resize the remaining markers, otherwise the filter reads as a
  // different map instead of the same map with some markers hidden. Cloud PCs share the scale,
  // so equal session counts draw equal sizes.
  const maxSessions = Math.max(...mappableLocations.map((m) => m.loc.sessionCount));

  const select = (key: string) => {
    onLocationSelect(key);
    document.getElementById(locationRowId(key))?.scrollIntoView({ behavior: "smooth", block: "center" });
  };

  return (
    <MapContainer
      center={[30, 0]}
      zoom={2}
      style={{ height: "100%", width: "100%", borderRadius: "0.5rem", zIndex: 0 }}
      scrollWheelZoom={true}
    >
      <TileLayer
        attribution='&copy; <a href="https://www.openstreetmap.org/copyright">OpenStreetMap</a>'
        url="https://{s}.tile.openstreetmap.org/{z}/{x}/{y}.png"
      />
      <FitBounds locations={mappableLocations} />
      {mappableLocations.map(({ loc, coords, cloudPc, key }) => {
        const isSelected = selectedLocation === key;
        const bucket = colorMode.resolve(loc, globalAverages);
        if (!bucketFilterAllows(bucketFilter, bucket)) return null;
        const radius = getMarkerRadius(loc.sessionCount, maxSessions);
        if (cloudPc) {
          // Marker (marker pane) draws above the circles (overlay pane): a Cloud PC region in the
          // same city as an office stays visible on top of the office's circle.
          const { icon, side } = cloudPcIcon(radius, bucket.hex, isSelected);
          return (
            <Marker key={key} position={coords} icon={icon} eventHandlers={{ click: () => select(key) }}>
              <Tooltip direction="top" offset={[0, -Math.round(side * 0.7)]} opacity={0.95}>
                <LocationTooltipBody loc={loc} cloudPc />
              </Tooltip>
            </Marker>
          );
        }
        return (
          <CircleMarker
            key={key}
            center={coords}
            radius={radius}
            pathOptions={{
              color: isSelected ? SELECTED_HEX : bucket.hex,
              fillColor: bucket.hex,
              fillOpacity: isSelected ? 0.9 : 0.7,
              weight: isSelected ? 3 : 1.5,
            }}
            eventHandlers={{ click: () => select(key) }}
          >
            <Tooltip direction="top" offset={[0, -10]} opacity={0.95}>
              <LocationTooltipBody loc={loc} cloudPc={false} />
            </Tooltip>
          </CircleMarker>
        );
      })}
    </MapContainer>
  );
}
