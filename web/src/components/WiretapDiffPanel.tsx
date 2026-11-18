"use client";

import React, { useEffect, useMemo, useRef, useState } from "react";
import {
  Activity,
  AlertTriangle,
  Check,
  CheckCircle2,
  Clock,
  Copy,
  Database,
  GitCompare,
  Hash,
  Loader2,
  Play,
  Plus,
  Radio,
  RefreshCw,
  Search,
  X,
} from "lucide-react";
import type {
  ReplayComparisonDto,
  WiretapCassetteDto,
} from "@/lib/types";
import type { RecordWiretapRequest } from "@/lib/api";

interface WiretapDiffPanelProps {
  cassettes: WiretapCassetteDto[];
  selectedCassetteId: string | null;
  searchQuery: string;
  loadingList: boolean;
  replayResult: ReplayComparisonDto | null;
  replayLoading: boolean;
  replayError: string | null;
  recordLoading: boolean;
  recordError?: string | null;
  onSearchChange: (q: string) => void;
  onRefresh: () => void;
  onSelectCassette: (id: string) => void;
  onRecordCassette: (payload: RecordWiretapRequest) => Promise<boolean | void>;
  onRunReplay: (
    cassetteId: string,
    targetUrl?: string,
    samplesCount?: number
  ) => Promise<void>;
}

function tryPrettyJson(raw: string): string {
  const trimmed = raw.trim();
  if (!trimmed) return "(empty)";
  try {
    const parsed: unknown = JSON.parse(trimmed);
    return JSON.stringify(parsed, null, 2);
  } catch {
    return raw;
  }
}

function methodBadgeClass(method: string): string {
  switch (method.toUpperCase()) {
    case "GET":
      return "border-emerald-500/35 bg-emerald-500/15 text-emerald-300";
    case "POST":
      return "border-blue-500/35 bg-blue-500/15 text-blue-300";
    case "PUT":
    case "PATCH":
      return "border-amber-500/35 bg-amber-500/15 text-amber-300";
    case "DELETE":
      return "border-rose-500/35 bg-rose-500/15 text-rose-300";
    default:
      return "border-slate-500/35 bg-slate-500/15 text-slate-300";
  }
}

function statusBadgeClass(status: number): string {
  if (status >= 200 && status < 300) {
    return "text-emerald-300 bg-emerald-500/15 border-emerald-500/30";
  }
  if (status >= 400 && status < 500) {
    return "text-amber-300 bg-amber-500/15 border-amber-500/30";
  }
  if (status >= 500) {
    return "text-rose-300 bg-rose-500/15 border-rose-500/30";
  }
  return "text-slate-300 bg-slate-500/15 border-slate-500/30";
}

function diffTypeBadgeClass(diffType: string): string {
  switch (diffType.toLowerCase()) {
    case "added":
      return "border-emerald-500/40 bg-emerald-500/15 text-emerald-300";
    case "removed":
      return "border-rose-500/40 bg-rose-500/15 text-rose-300";
    case "typechanged":
      return "border-violet-500/40 bg-violet-500/15 text-violet-300";
    default:
      return "border-amber-500/40 bg-amber-500/15 text-amber-300";
  }
}

function formatPValue(p: number): string {
  if (!Number.isFinite(p)) return "N/A";
  if (p < 0.0001) return p.toExponential(2);
  return p.toFixed(4);
}

export default function WiretapDiffPanel({
  cassettes,
  selectedCassetteId,
  searchQuery,
  loadingList,
  replayResult,
  replayLoading,
  replayError,
  recordLoading,
  recordError,
  onSearchChange,
  onRefresh,
  onSelectCassette,
  onRecordCassette,
  onRunReplay,
}: WiretapDiffPanelProps) {
  const [inspectorTab, setInspectorTab] = useState<
    "response" | "request" | "headers"
  >("response");
  const [targetUrl, setTargetUrl] = useState("");
  const [samplesInput, setSamplesInput] = useState<string>("8");
  const [copiedHash, setCopiedHash] = useState(false);
  const copiedTimerRef = useRef<number | null>(null);

  // Record modal/drawer state
  const [showRecordForm, setShowRecordForm] = useState(false);
  const [recMethod, setRecMethod] = useState("GET");
  const [recPath, setRecPath] = useState("/api/orders/1042");
  const [recStatusInput, setRecStatusInput] = useState("200");
  const [recDurationInput, setRecDurationInput] = useState("14.5");
  const [recTargetUrl, setRecTargetUrl] = useState("");
  const [recRequestBody, setRecRequestBody] = useState("");
  const [recResponseBody, setRecResponseBody] = useState(
    '{\n  "id": 1042,\n  "totalCents": 12900,\n  "couponCode": "SPRING25"\n}'
  );
  const [localRecordError, setLocalRecordError] = useState<string | null>(null);

  useEffect(() => {
    return () => {
      if (copiedTimerRef.current !== null) {
        window.clearTimeout(copiedTimerRef.current);
      }
    };
  }, []);

  const selectedCassette = useMemo(
    () => cassettes.find((c) => c.id === selectedCassetteId) ?? cassettes[0] ?? null,
    [cassettes, selectedCassetteId]
  );

  const prettyInspectorContent = useMemo(() => {
    if (!selectedCassette) return "";
    if (inspectorTab === "response") {
      return tryPrettyJson(selectedCassette.responseBody);
    }
    if (inspectorTab === "request") {
      return tryPrettyJson(selectedCassette.requestBody);
    }
    return tryPrettyJson(selectedCassette.requestHeadersJson);
  }, [selectedCassette, inspectorTab]);

  const handleCopyMerkle = async () => {
    if (!selectedCassette) return;
    try {
      await navigator.clipboard.writeText(selectedCassette.merkleHash);
      setCopiedHash(true);
      if (copiedTimerRef.current !== null) {
        window.clearTimeout(copiedTimerRef.current);
      }
      copiedTimerRef.current = window.setTimeout(() => {
        setCopiedHash(false);
        copiedTimerRef.current = null;
      }, 1800);
    } catch {
      // Clipboard unavailable
    }
  };

  const handleRecordSubmit = async (e: React.FormEvent) => {
    e.preventDefault();
    setLocalRecordError(null);
    const parsedStatus = Number(recStatusInput);
    const safeStatus =
      Number.isFinite(parsedStatus) && parsedStatus >= 100 && parsedStatus <= 599
        ? Math.trunc(parsedStatus)
        : 200;
    const parsedDuration = Number(recDurationInput);
    const safeDuration =
      Number.isFinite(parsedDuration) && parsedDuration >= 0
        ? parsedDuration
        : 15.0;

    try {
      const result = await onRecordCassette({
        httpMethod: recMethod,
        pathAndQuery: recPath,
        statusCode: safeStatus,
        durationMs: safeDuration,
        requestHeadersJson: JSON.stringify({
          "Content-Type": "application/json",
          "X-Specter-Source": "web-studio",
        }),
        requestBody: recRequestBody,
        responseBody: recResponseBody,
        ...(recTargetUrl.trim().length > 0
          ? { targetUrl: recTargetUrl.trim() }
          : {}),
      });
      if (result !== false) {
        setShowRecordForm(false);
      }
    } catch (err) {
      setLocalRecordError(
        err instanceof Error ? err.message : "Failed to record cassette"
      );
    }
  };

  const handleRunReplay = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!selectedCassette) return;
    const parsedSamples = Number(samplesInput);
    const clampedSamples = Number.isFinite(parsedSamples)
      ? Math.max(1, Math.min(100, Math.trunc(parsedSamples)))
      : 5;
    setSamplesInput(String(clampedSamples));
    await onRunReplay(selectedCassette.id, targetUrl, clampedSamples);
  };

  const activeReplay =
    replayResult && selectedCassette && replayResult.cassetteId === selectedCassette.id
      ? replayResult
      : null;

  return (
    <div className="grid grid-cols-1 gap-4 xl:grid-cols-12">
      {/* Left Column: FTS5 Search & Cassette List */}
      <div className="flex flex-col rounded-xl border border-[#1F293D] bg-[#101521] xl:col-span-4">
        <div className="border-b border-[#1F293D] p-4">
          <div className="flex items-center justify-between gap-2">
            <div className="flex items-center gap-2">
              <Database className="h-4 w-4 text-cyan-400" />
              <h2 className="text-sm font-semibold text-slate-100">
                Wiretap Cassettes (SQLite FTS5)
              </h2>
            </div>
            <div className="flex items-center gap-1.5">
              <button
                type="button"
                onClick={() => setShowRecordForm((v) => !v)}
                className="inline-flex items-center gap-1 rounded-md border border-cyan-500/40 bg-cyan-500/15 px-2 py-1 text-[11px] font-medium text-cyan-300 transition hover:bg-cyan-500/25"
              >
                <Plus className="h-3 w-3" />
                Capture
              </button>
              <button
                type="button"
                onClick={onRefresh}
                title="Refresh cassettes"
                className="rounded-md border border-[#1F293D] bg-[#0A0D14] p-1.5 text-slate-300 transition hover:border-slate-500 hover:text-white"
              >
                <RefreshCw
                  className={`h-3.5 w-3.5 ${loadingList ? "animate-spin" : ""}`}
                />
              </button>
            </div>
          </div>

          {/* FTS5 Search Input */}
          <div className="relative mt-3">
            <Search className="pointer-events-none absolute left-3 top-1/2 h-3.5 w-3.5 -translate-y-1/2 text-slate-500" />
            <input
              type="text"
              value={searchQuery}
              onChange={(e) => onSearchChange(e.target.value)}
              placeholder="FTS5 search (e.g. orders, POST, couponCode, 500)..."
              className="w-full rounded-lg border border-[#1F293D] bg-[#0A0D14] py-2 pl-8 pr-8 font-mono text-xs text-slate-100 placeholder-slate-500 outline-none transition focus:border-cyan-500/70"
            />
            {searchQuery.length > 0 && (
              <button
                type="button"
                onClick={() => onSearchChange("")}
                className="absolute right-2.5 top-1/2 -translate-y-1/2 text-slate-500 hover:text-slate-200"
                title="Clear FTS5 search"
              >
                <X className="h-3.5 w-3.5" />
              </button>
            )}
          </div>

          {/* Inline Record Cassette Drawer */}
          {showRecordForm && (
            <form
              onSubmit={handleRecordSubmit}
              className="mt-3 space-y-2.5 rounded-lg border border-cyan-500/30 bg-[#0A0D14] p-3"
            >
              <div className="flex items-center justify-between text-xs font-semibold text-cyan-300">
                <span>Record HTTP Cassette</span>
                <button
                  type="button"
                  onClick={() => setShowRecordForm(false)}
                  className="text-slate-500 hover:text-slate-300"
                >
                  <X className="h-3.5 w-3.5" />
                </button>
              </div>
              <div className="grid grid-cols-3 gap-2">
                <select
                  value={recMethod}
                  onChange={(e) => setRecMethod(e.target.value)}
                  className="rounded border border-[#1F293D] bg-[#101521] px-2 py-1 font-mono text-xs text-slate-200 outline-none"
                >
                  <option value="GET">GET</option>
                  <option value="POST">POST</option>
                  <option value="PUT">PUT</option>
                  <option value="PATCH">PATCH</option>
                  <option value="DELETE">DELETE</option>
                </select>
                <input
                  type="number"
                  min={100}
                  max={599}
                  value={recStatusInput}
                  onChange={(e) => setRecStatusInput(e.target.value)}
                  placeholder="Status"
                  className="rounded border border-[#1F293D] bg-[#101521] px-2 py-1 font-mono text-xs text-slate-200 outline-none"
                />
                <input
                  type="number"
                  min={0}
                  step="0.1"
                  value={recDurationInput}
                  onChange={(e) => setRecDurationInput(e.target.value)}
                  placeholder="ms"
                  className="rounded border border-[#1F293D] bg-[#101521] px-2 py-1 font-mono text-xs text-slate-200 outline-none"
                />
              </div>
              <input
                type="text"
                value={recPath}
                onChange={(e) => setRecPath(e.target.value)}
                placeholder="/api/orders/1042"
                required
                className="w-full rounded border border-[#1F293D] bg-[#101521] px-2 py-1 font-mono text-xs text-slate-200 outline-none"
              />
              <input
                type="text"
                value={recTargetUrl}
                onChange={(e) => setRecTargetUrl(e.target.value)}
                placeholder="Optional proxy targetUrl (https://... or mock://...)"
                className="w-full rounded border border-[#1F293D] bg-[#101521] px-2 py-1 font-mono text-xs text-slate-200 placeholder-slate-500 outline-none"
              />
              {(localRecordError || recordError) && (
                <div className="rounded border border-rose-500/40 bg-rose-950/30 px-2.5 py-1.5 text-[11px] text-rose-200">
                  {localRecordError ?? recordError}
                </div>
              )}
              <textarea
                rows={2}
                value={recRequestBody}
                onChange={(e) => setRecRequestBody(e.target.value)}
                placeholder="Request JSON (optional)"
                className="w-full rounded border border-[#1F293D] bg-[#101521] px-2 py-1 font-mono text-[11px] text-slate-200 outline-none"
              />
              <textarea
                rows={3}
                value={recResponseBody}
                onChange={(e) => setRecResponseBody(e.target.value)}
                placeholder="Response JSON"
                className="w-full rounded border border-[#1F293D] bg-[#101521] px-2 py-1 font-mono text-[11px] text-slate-200 outline-none"
              />
              <button
                type="submit"
                disabled={recordLoading}
                className="flex w-full items-center justify-center gap-1.5 rounded-md bg-cyan-500 px-3 py-1.5 text-xs font-semibold text-slate-950 transition hover:bg-cyan-400 disabled:opacity-50"
              >
                {recordLoading ? (
                  <Loader2 className="h-3.5 w-3.5 animate-spin" />
                ) : (
                  <Radio className="h-3.5 w-3.5" />
                )}
                Save Cassette to WAL Store
              </button>
            </form>
          )}
        </div>

        {/* Cassette Items */}
        <div className="max-h-[640px] flex-1 space-y-2 overflow-y-auto p-3">
          {cassettes.length === 0 ? (
            <div className="rounded-lg border border-dashed border-[#1F293D] p-6 text-center text-xs text-slate-500">
              {loadingList
                ? "Searching SQLite FTS5 index..."
                : "No wiretap cassettes match your query."}
            </div>
          ) : (
            cassettes.map((cassette) => {
              const active = selectedCassette?.id === cassette.id;
              return (
                <button
                  key={cassette.id}
                  type="button"
                  onClick={() => onSelectCassette(cassette.id)}
                  className={`w-full rounded-lg border p-3 text-left transition ${
                    active
                      ? "border-cyan-500/60 bg-[#151D2F]"
                      : "border-[#1B2436] bg-[#0A0D14] hover:border-[#2C3A57] hover:bg-[#0E1320]"
                  }`}
                >
                  <div className="flex items-center justify-between gap-2">
                    <span
                      className={`rounded border px-1.5 py-0.5 font-mono text-[10px] font-semibold ${methodBadgeClass(
                        cassette.httpMethod
                      )}`}
                    >
                      {cassette.httpMethod}
                    </span>
                    <span
                      className={`rounded border px-1.5 py-0.5 font-mono text-[10px] font-semibold ${statusBadgeClass(
                        cassette.statusCode
                      )}`}
                    >
                      {cassette.statusCode}
                    </span>
                    <span className="ml-auto inline-flex items-center gap-1 font-mono text-[11px] text-slate-400">
                      <Clock className="h-3 w-3 text-slate-500" />
                      {cassette.durationMs.toFixed(1)} ms
                    </span>
                  </div>

                  <div className="mt-1.5 truncate font-mono text-xs font-medium text-slate-100">
                    {cassette.pathAndQuery}
                  </div>

                  <div className="mt-1.5 flex items-center justify-between gap-2 font-mono text-[10px] text-slate-500">
                    <span className="inline-flex items-center gap-1 truncate">
                      <Hash className="h-3 w-3 text-cyan-500/70" />
                      {cassette.merkleHash.slice(0, 14)}…
                    </span>
                    <span className="shrink-0">
                      {new Date(cassette.capturedAtUtc).toLocaleTimeString()}
                    </span>
                  </div>
                </button>
              );
            })
          )}
        </div>
      </div>

      {/* Right Column: Inspector + Differential Replay & Side-by-Side Diffs */}
      <div className="flex flex-col gap-4 xl:col-span-8">
        {!selectedCassette ? (
          <div className="flex min-h-[360px] items-center justify-center rounded-xl border border-[#1F293D] bg-[#101521] p-8 text-center">
            <div>
              <GitCompare className="mx-auto h-8 w-8 text-slate-600" />
              <p className="mt-2 text-sm font-medium text-slate-300">
                Select a captured HTTP cassette to inspect payloads and run differential replay
              </p>
            </div>
          </div>
        ) : (
          <>
            {/* Cassette Inspector & Replay Controls */}
            <div className="rounded-xl border border-[#1F293D] bg-[#101521] p-4">
              <div className="flex flex-wrap items-start justify-between gap-3">
                <div>
                  <div className="flex flex-wrap items-center gap-2">
                    <span
                      className={`rounded border px-2 py-0.5 font-mono text-xs font-semibold ${methodBadgeClass(
                        selectedCassette.httpMethod
                      )}`}
                    >
                      {selectedCassette.httpMethod}
                    </span>
                    <h3 className="font-mono text-sm font-semibold text-white">
                      {selectedCassette.pathAndQuery}
                    </h3>
                    <span
                      className={`rounded border px-2 py-0.5 font-mono text-xs font-semibold ${statusBadgeClass(
                        selectedCassette.statusCode
                      )}`}
                    >
                      HTTP {selectedCassette.statusCode}
                    </span>
                  </div>
                  <div className="mt-1.5 flex flex-wrap items-center gap-3 font-mono text-[11px] text-slate-400">
                    <span>ID: {selectedCassette.id}</span>
                    <span>Baseline: {selectedCassette.durationMs.toFixed(2)} ms</span>
                    <button
                      type="button"
                      onClick={handleCopyMerkle}
                      title="Copy full SHA-256 Merkle hash"
                      className="inline-flex items-center gap-1 rounded border border-[#1F293D] bg-[#0A0D14] px-2 py-0.5 text-cyan-300 transition hover:border-cyan-500/50"
                    >
                      <Hash className="h-3 w-3" />
                      <span>Merkle: {selectedCassette.merkleHash.slice(0, 18)}…</span>
                      {copiedHash ? (
                        <Check className="h-3 w-3 text-emerald-400" />
                      ) : (
                        <Copy className="h-3 w-3 text-slate-500" />
                      )}
                    </button>
                  </div>
                </div>
              </div>

              {/* Payload / Headers Inspector Tabs */}
              <div className="mt-4">
                <div className="flex items-center gap-1 border-b border-[#1F293D]">
                  {(
                    [
                      { id: "response", label: "Response Payload" },
                      { id: "request", label: "Request Body" },
                      { id: "headers", label: "Request Headers" },
                    ] as const
                  ).map((tab) => (
                    <button
                      key={tab.id}
                      type="button"
                      onClick={() => setInspectorTab(tab.id)}
                      className={`border-b-2 px-3 py-2 text-xs font-medium transition ${
                        inspectorTab === tab.id
                          ? "border-cyan-400 text-cyan-300"
                          : "border-transparent text-slate-400 hover:text-slate-200"
                      }`}
                    >
                      {tab.label}
                    </button>
                  ))}
                </div>
                <pre className="mt-2 max-h-52 overflow-auto rounded-lg border border-[#1B2436] bg-[#080B12] p-3 font-mono text-xs text-slate-200">
                  {prettyInspectorContent}
                </pre>
              </div>

              {/* Differential Replay Form */}
              <form
                onSubmit={handleRunReplay}
                className="mt-4 flex flex-col gap-3 rounded-xl border border-[#1F293D] bg-[#0A0D14] p-3 sm:flex-row sm:items-end"
              >
                <div className="flex-1">
                  <label className="block text-[11px] font-medium uppercase tracking-wider text-slate-400">
                    Candidate Target URL (optional)
                  </label>
                  <input
                    type="text"
                    value={targetUrl}
                    onChange={(e) => setTargetUrl(e.target.value)}
                    placeholder="Leave blank for daemon self-echo (/api/v1/wiretap/echo/{id}) or enter http://..."
                    className="mt-1 w-full rounded-lg border border-[#1F293D] bg-[#101521] px-3 py-2 font-mono text-xs text-slate-100 placeholder-slate-500 outline-none transition focus:border-cyan-500/70"
                  />
                </div>

                <div className="w-full sm:w-32">
                  <label className="block text-[11px] font-medium uppercase tracking-wider text-slate-400">
                    Samples (N)
                  </label>
                  <input
                    type="number"
                    min={1}
                    max={100}
                    value={samplesInput}
                    onChange={(e) => setSamplesInput(e.target.value)}
                    className="mt-1 w-full rounded-lg border border-[#1F293D] bg-[#101521] px-3 py-2 font-mono text-xs text-slate-100 outline-none transition focus:border-cyan-500/70"
                  />
                </div>

                <button
                  type="submit"
                  disabled={replayLoading}
                  className="inline-flex items-center justify-center gap-2 rounded-lg bg-cyan-500 px-4 py-2 text-xs font-semibold text-slate-950 transition hover:bg-cyan-400 disabled:opacity-50"
                >
                  {replayLoading ? (
                    <Loader2 className="h-3.5 w-3.5 animate-spin" />
                  ) : (
                    <Play className="h-3.5 w-3.5" />
                  )}
                  Run Differential Replay
                </button>
              </form>

              {replayError && (
                <div className="mt-3 rounded-lg border border-red-500/40 bg-red-950/30 p-3 text-xs text-red-200">
                  <span className="font-semibold text-red-300">Replay failed: </span>
                  {replayError}
                </div>
              )}
            </div>

            {/* Differential Replay Results */}
            {activeReplay && (
              <div className="rounded-xl border border-[#1F293D] bg-[#101521] p-4 space-y-4">
                {/* Result Header & Badges */}
                <div className="flex flex-wrap items-center justify-between gap-2">
                  <div className="flex items-center gap-2">
                    <Activity className="h-4 w-4 text-cyan-400" />
                    <h3 className="text-sm font-semibold text-slate-100">
                      Differential Replay Telemetry
                    </h3>
                    <span className="font-mono text-xs text-slate-400">
                      → {activeReplay.targetUrl} (n={activeReplay.samplesCount})
                    </span>
                  </div>

                  <div className="flex flex-wrap items-center gap-2">
                    {activeReplay.isPerformanceRegression ? (
                      <span className="inline-flex items-center gap-1.5 rounded-md border border-rose-500/40 bg-rose-500/15 px-2.5 py-1 font-mono text-xs font-semibold text-rose-300">
                        <AlertTriangle className="h-3.5 w-3.5" />
                        PERFORMANCE REGRESSION
                      </span>
                    ) : (
                      <span className="inline-flex items-center gap-1.5 rounded-md border border-emerald-500/40 bg-emerald-500/15 px-2.5 py-1 font-mono text-xs font-semibold text-emerald-300">
                        <CheckCircle2 className="h-3.5 w-3.5" />
                        NO REGRESSION
                      </span>
                    )}

                    {activeReplay.isPayloadIdentical ? (
                      <span className="inline-flex items-center gap-1.5 rounded-md border border-emerald-500/40 bg-emerald-500/15 px-2.5 py-1 font-mono text-xs font-semibold text-emerald-300">
                        <CheckCircle2 className="h-3.5 w-3.5" />
                        PAYLOAD IDENTICAL
                      </span>
                    ) : (
                      <span className="inline-flex items-center gap-1.5 rounded-md border border-amber-500/40 bg-amber-500/15 px-2.5 py-1 font-mono text-xs font-semibold text-amber-300">
                        <GitCompare className="h-3.5 w-3.5" />
                        {activeReplay.payloadDiffs.length} STRUCTURAL DIFF(S)
                      </span>
                    )}
                  </div>
                </div>

                {/* Welch's t-test & Latency KPIs */}
                <div className="grid grid-cols-2 gap-3 sm:grid-cols-5">
                  <div className="rounded-lg border border-[#1B2436] bg-[#0A0D14] p-3">
                    <div className="text-[10px] font-mono uppercase tracking-wider text-slate-500">
                      Baseline
                    </div>
                    <div className="mt-1 font-mono text-lg font-bold text-slate-100">
                      {activeReplay.baselineMs.toFixed(2)}
                      <span className="ml-1 text-xs font-normal text-slate-400">
                        ms
                      </span>
                    </div>
                  </div>

                  <div className="rounded-lg border border-[#1B2436] bg-[#0A0D14] p-3">
                    <div className="text-[10px] font-mono uppercase tracking-wider text-slate-500">
                      Candidate Mean
                    </div>
                    <div
                      className={`mt-1 font-mono text-lg font-bold ${
                        activeReplay.isPerformanceRegression
                          ? "text-rose-400"
                          : "text-emerald-300"
                      }`}
                    >
                      {activeReplay.candidateMeanMs.toFixed(2)}
                      <span className="ml-1 text-xs font-normal text-slate-400">
                        ms
                      </span>
                    </div>
                  </div>

                  <div className="rounded-lg border border-[#1B2436] bg-[#0A0D14] p-3">
                    <div className="text-[10px] font-mono uppercase tracking-wider text-slate-500">
                      Candidate P95
                    </div>
                    <div className="mt-1 font-mono text-lg font-bold text-amber-300">
                      {activeReplay.candidateP95Ms.toFixed(2)}
                      <span className="ml-1 text-xs font-normal text-slate-400">
                        ms
                      </span>
                    </div>
                  </div>

                  <div className="rounded-lg border border-[#1B2436] bg-[#0A0D14] p-3">
                    <div className="text-[10px] font-mono uppercase tracking-wider text-slate-500">
                      Welch t-statistic
                    </div>
                    <div className="mt-1 font-mono text-lg font-bold text-cyan-300">
                      {Number.isFinite(activeReplay.welchTStatistic)
                        ? activeReplay.welchTStatistic.toFixed(3)
                        : "0.000"}
                    </div>
                  </div>

                  <div className="rounded-lg border border-[#1B2436] bg-[#0A0D14] p-3">
                    <div className="text-[10px] font-mono uppercase tracking-wider text-slate-500">
                      Welch p-value
                    </div>
                    <div
                      className={`mt-1 font-mono text-lg font-bold ${
                        activeReplay.welchPValue < 0.05
                          ? "text-rose-300"
                          : "text-slate-200"
                      }`}
                    >
                      {formatPValue(activeReplay.welchPValue)}
                    </div>
                  </div>
                </div>

                {/* Side-by-Side JSON Diffs */}
                <div>
                  <h4 className="mb-2 flex items-center gap-1.5 text-xs font-semibold uppercase tracking-wider text-slate-300">
                    <GitCompare className="h-3.5 w-3.5 text-cyan-400" />
                    Side-by-Side Structural JSON Diff
                  </h4>

                  {activeReplay.isPayloadIdentical &&
                  activeReplay.payloadDiffs.length === 0 ? (
                    <div className="grid grid-cols-1 gap-3 md:grid-cols-2">
                      <div className="rounded-lg border border-emerald-500/25 bg-[#080B12] p-3">
                        <div className="mb-1.5 font-mono text-[11px] font-semibold text-slate-400">
                          BASELINE RESPONSE
                        </div>
                        <pre className="max-h-48 overflow-auto font-mono text-xs text-slate-300">
                          {tryPrettyJson(selectedCassette.responseBody)}
                        </pre>
                      </div>
                      <div className="rounded-lg border border-emerald-500/25 bg-emerald-950/10 p-3">
                        <div className="mb-1.5 flex items-center justify-between font-mono text-[11px] font-semibold text-emerald-300">
                          <span>CANDIDATE VERIFICATION</span>
                          <span>MERKLE PARITY MATCH (VOLATILE KEYS NORMALIZED)</span>
                        </div>
                        <pre className="max-h-48 overflow-auto font-mono text-xs text-emerald-200/90">
                          {tryPrettyJson(selectedCassette.responseBody)}
                        </pre>
                      </div>
                    </div>
                  ) : (
                    <div className="space-y-3">
                      <div className="overflow-x-auto rounded-lg border border-[#1F293D] bg-[#080B12]">
                        <table className="w-full border-collapse text-left font-mono text-xs">
                          <thead>
                            <tr className="border-b border-[#1F293D] bg-[#0D121D] text-[11px] text-slate-400">
                              <th className="px-3 py-2">JSONPath</th>
                              <th className="px-3 py-2">Diff Type</th>
                              <th className="px-3 py-2 text-rose-300">
                                Baseline (Old)
                              </th>
                              <th className="px-3 py-2 text-emerald-300">
                                Candidate (New)
                              </th>
                            </tr>
                          </thead>
                          <tbody className="divide-y divide-[#182030]">
                            {activeReplay.payloadDiffs.map((diff, idx) => (
                              <tr
                                key={`${diff.jsonPath}-${idx}`}
                                className="hover:bg-[#101521]"
                              >
                                <td className="px-3 py-2 font-semibold text-cyan-300">
                                  {diff.jsonPath}
                                </td>
                                <td className="px-3 py-2">
                                  <span
                                    className={`rounded border px-1.5 py-0.5 text-[10px] font-semibold ${diffTypeBadgeClass(
                                      diff.diffType
                                    )}`}
                                  >
                                    {diff.diffType}
                                  </span>
                                </td>
                                <td className="px-3 py-2 bg-rose-950/15 text-rose-200 break-all">
                                  {diff.oldValue ?? (
                                    <span className="italic text-slate-500">
                                      null / absent
                                    </span>
                                  )}
                                </td>
                                <td className="px-3 py-2 bg-emerald-950/15 text-emerald-200 break-all">
                                  {diff.newValue ?? (
                                    <span className="italic text-slate-500">
                                      null / absent
                                    </span>
                                  )}
                                </td>
                              </tr>
                            ))}
                          </tbody>
                        </table>
                      </div>

                      {/* Side-by-Side Raw Baseline vs Candidate Delta Snapshot */}
                      <div className="grid grid-cols-1 gap-3 md:grid-cols-2">
                        <div className="rounded-lg border border-rose-500/20 bg-[#080B12] p-3">
                          <div className="mb-1.5 font-mono text-[11px] font-semibold text-rose-300">
                            BASELINE PAYLOAD SNAPSHOT
                          </div>
                          <pre className="max-h-44 overflow-auto font-mono text-xs text-slate-300">
                            {tryPrettyJson(selectedCassette.responseBody)}
                          </pre>
                        </div>
                        <div className="rounded-lg border border-amber-500/20 bg-[#080B12] p-3">
                          <div className="mb-1.5 font-mono text-[11px] font-semibold text-amber-300">
                            CANDIDATE DRIFT DELTAS
                          </div>
                          <pre className="max-h-44 overflow-auto font-mono text-xs text-amber-100">
                            {JSON.stringify(activeReplay.payloadDiffs, null, 2)}
                          </pre>
                        </div>
                      </div>
                    </div>
                  )}
                </div>
              </div>
            )}
          </>
        )}
      </div>
    </div>
  );
}
