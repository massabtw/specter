"use client";

import React, { useCallback, useEffect, useMemo, useRef, useState } from "react";
import {
  HubConnection,
  HubConnectionBuilder,
  HubConnectionState,
  LogLevel,
} from "@microsoft/signalr";
import {
  Activity,
  AlertTriangle,
  FolderGit2,
  GitBranch,
  Layers,
  Loader2,
  Network,
  Play,
  Radio,
  RefreshCw,
  Server,
  ShieldAlert,
  ShieldCheck,
  Terminal,
  Wifi,
  WifiOff,
  Zap,
} from "lucide-react";
import BlastRadiusPanel from "@/components/BlastRadiusPanel";
import DiagnosticsExplorer from "@/components/DiagnosticsExplorer";
import LineageCanvasGraph from "@/components/LineageCanvasGraph";
import WiretapDiffPanel from "@/components/WiretapDiffPanel";
import {
  checkHealth,
  fetchBlastRadius,
  getApiBaseUrl,
  recordWiretap,
  replayWiretap,
  scanRepository,
  searchWiretap,
  type RecordWiretapRequest,
} from "@/lib/api";
import {
  normalizeSeverity,
  type BlastRadiusReport,
  type HypergraphNode,
  type ReplayComparisonDto,
  type ScanReportDto,
  type WiretapCassetteDto,
} from "@/lib/types";

type StudioTab = "lineage" | "diagnostics" | "wiretap";
type SignalRStatus = "connecting" | "connected" | "reconnecting" | "disconnected";

const PRESET_REPOS = [
  { label: "SampleCommerceRepo", path: "samples/SampleCommerceRepo" },
  { label: "Workspace Root (.)", path: "." },
] as const;

export default function SpecterStudioPage() {
  const [activeTab, setActiveTab] = useState<StudioTab>("lineage");
  const [repoInput, setRepoInput] = useState("samples/SampleCommerceRepo");
  const [activeRepoPath, setActiveRepoPath] = useState(
    "samples/SampleCommerceRepo"
  );

  // Daemon health & SignalR telemetry
  const [healthOk, setHealthOk] = useState<boolean | null>(null);
  const [healthLabel, setHealthLabel] = useState("Checking daemon...");
  const [signalrStatus, setSignalrStatus] =
    useState<SignalRStatus>("connecting");
  const [lastSignalrEvent, setLastSignalrEvent] = useState<string | null>(null);

  // Scan state
  const [scanReport, setScanReport] = useState<ScanReportDto | null>(null);
  const [scanLoading, setScanLoading] = useState(true);
  const [scanError, setScanError] = useState<string | null>(null);

  // Selection & Blast Radius state
  const [selectedNodeId, setSelectedNodeId] = useState<string | null>(null);
  const [blastReport, setBlastReport] = useState<BlastRadiusReport | null>(null);
  const [blastLoading, setBlastLoading] = useState(false);
  const [blastError, setBlastError] = useState<string | null>(null);

  // Wiretap & Differential Replay state
  const [cassettes, setCassettes] = useState<WiretapCassetteDto[]>([]);
  const [selectedCassetteId, setSelectedCassetteId] = useState<string | null>(
    null
  );
  const [wiretapQuery, setWiretapQuery] = useState("");
  const [wiretapLoading, setWiretapLoading] = useState(false);
  const [recordLoading, setRecordLoading] = useState(false);
  const [recordError, setRecordError] = useState<string | null>(null);
  const [replayResult, setReplayResult] = useState<ReplayComparisonDto | null>(
    null
  );
  const [replayLoading, setReplayLoading] = useState(false);
  const [replayError, setReplayError] = useState<string | null>(null);

  const wiretapQueryRef = useRef(wiretapQuery);
  wiretapQueryRef.current = wiretapQuery;
  const activeRepoRef = useRef(activeRepoPath);
  activeRepoRef.current = activeRepoPath;

  const scanAbortRef = useRef<AbortController | null>(null);
  const blastAbortRef = useRef<AbortController | null>(null);
  const wiretapAbortRef = useRef<AbortController | null>(null);
  const replayAbortRef = useRef<AbortController | null>(null);
  const scanSeqRef = useRef(0);
  const blastSeqRef = useRef(0);
  const wiretapSeqRef = useRef(0);
  const replaySeqRef = useRef(0);
  const signalrReconnectTriggerRef = useRef<(() => void) | null>(null);
  const hasMountedQueryEffectRef = useRef(false);

  const isAbortError = (err: unknown): boolean =>
    err instanceof DOMException && err.name === "AbortError";

  const refreshHealth = useCallback(async () => {
    try {
      const res = await checkHealth();
      setHealthOk(res.ok);
      setHealthLabel(res.ok ? `Daemon OK (${res.statusText})` : res.statusText);
    } catch {
      setHealthOk(false);
      setHealthLabel("Daemon unreachable");
    }
  }, []);

  const runScan = useCallback(async (targetPath: string) => {
    const trimmed = targetPath.trim() || "samples/SampleCommerceRepo";
    scanAbortRef.current?.abort();
    const controller = new AbortController();
    scanAbortRef.current = controller;
    const seq = ++scanSeqRef.current;

    setScanLoading(true);
    setScanError(null);
    setActiveRepoPath(trimmed);
    setRepoInput(trimmed);

    try {
      const report = await scanRepository(trimmed, controller.signal);
      if (seq !== scanSeqRef.current) return;
      setScanReport(report);
      setHealthOk(true);
      setHealthLabel("Daemon OK");
      setSelectedNodeId((prev) => {
        if (!prev) return null;
        const stillExists = report.nodes.some((n) => n.id === prev);
        if (!stillExists) {
          setBlastReport(null);
          setBlastError(null);
          return null;
        }
        return prev;
      });
    } catch (err) {
      if (isAbortError(err) || seq !== scanSeqRef.current) return;
      const message =
        err instanceof Error ? err.message : "Failed to scan repository";
      setScanError(message);
    } finally {
      if (seq === scanSeqRef.current) {
        setScanLoading(false);
      }
    }
  }, []);

  const triggerBlastRadius = useCallback(
    async (nodeId: string, repoOverride?: string) => {
      blastAbortRef.current?.abort();
      const controller = new AbortController();
      blastAbortRef.current = controller;
      const seq = ++blastSeqRef.current;

      setSelectedNodeId(nodeId);
      setBlastLoading(true);
      setBlastError(null);
      try {
        const result = await fetchBlastRadius(
          nodeId,
          repoOverride ?? activeRepoRef.current,
          controller.signal
        );
        if (seq !== blastSeqRef.current) return;
        setBlastReport(result);
      } catch (err) {
        if (isAbortError(err) || seq !== blastSeqRef.current) return;
        const message =
          err instanceof Error
            ? err.message
            : "Failed to calculate blast radius";
        setBlastError(message);
      } finally {
        if (seq === blastSeqRef.current) {
          setBlastLoading(false);
        }
      }
    },
    []
  );

  const handleSelectGraphNode = useCallback(
    (node: HypergraphNode | null) => {
      if (!node) {
        setSelectedNodeId(null);
        setBlastReport(null);
        setBlastError(null);
        return;
      }
      void triggerBlastRadius(node.id);
    },
    [triggerBlastRadius]
  );

  const handleInspectNodeFromDiagnostic = useCallback(
    (nodeId: string) => {
      setActiveTab("lineage");
      void triggerBlastRadius(nodeId);
    },
    [triggerBlastRadius]
  );

  const loadWiretap = useCallback(async (q: string) => {
    wiretapAbortRef.current?.abort();
    const controller = new AbortController();
    wiretapAbortRef.current = controller;
    const seq = ++wiretapSeqRef.current;

    setWiretapLoading(true);
    try {
      const list = await searchWiretap(q, controller.signal);
      if (seq !== wiretapSeqRef.current) return;
      setCassettes(list);
      setSelectedCassetteId((prev) => {
        if (prev && list.some((c) => c.id === prev)) return prev;
        return list[0]?.id ?? null;
      });
    } catch (err) {
      if (isAbortError(err)) return;
      // Keep prior list if transient error
    } finally {
      if (seq === wiretapSeqRef.current) {
        setWiretapLoading(false);
      }
    }
  }, []);

  const handleRecordCassette = useCallback(
    async (payload: RecordWiretapRequest): Promise<boolean> => {
      setRecordLoading(true);
      setRecordError(null);
      try {
        const created = await recordWiretap(payload);
        setCassettes((prev) => {
          const withoutDup = prev.filter((c) => c.id !== created.id);
          return [created, ...withoutDup];
        });
        setSelectedCassetteId(created.id);
        return true;
      } catch (err) {
        const message =
          err instanceof Error ? err.message : "Failed to record cassette";
        setRecordError(message);
        return false;
      } finally {
        setRecordLoading(false);
      }
    },
    []
  );

  const handleRunReplay = useCallback(
    async (cassetteId: string, targetUrl?: string, samplesCount?: number) => {
      replayAbortRef.current?.abort();
      const controller = new AbortController();
      replayAbortRef.current = controller;
      const seq = ++replaySeqRef.current;

      setReplayLoading(true);
      setReplayError(null);
      try {
        const comparison = await replayWiretap(
          {
            cassetteId,
            targetUrl,
            samplesCount,
          },
          controller.signal
        );
        if (seq !== replaySeqRef.current) return;
        setReplayResult(comparison);
      } catch (err) {
        if (isAbortError(err) || seq !== replaySeqRef.current) return;
        const message =
          err instanceof Error ? err.message : "Differential replay failed";
        setReplayError(message);
      } finally {
        if (seq === replaySeqRef.current) {
          setReplayLoading(false);
        }
      }
    },
    []
  );

  // Initial mount: check health, auto-scan SampleCommerceRepo, load wiretap cassettes once
  useEffect(() => {
    void refreshHealth();
    void runScan("samples/SampleCommerceRepo");
    void loadWiretap("");

    return () => {
      scanAbortRef.current?.abort();
      blastAbortRef.current?.abort();
      wiretapAbortRef.current?.abort();
      replayAbortRef.current?.abort();
    };
  }, [refreshHealth, runScan, loadWiretap]);

  // Debounced FTS5 Wiretap query (skip duplicate initial mount fetch)
  useEffect(() => {
    if (!hasMountedQueryEffectRef.current) {
      hasMountedQueryEffectRef.current = true;
      return;
    }

    const timer = window.setTimeout(() => {
      void loadWiretap(wiretapQuery);
    }, 200);
    return () => window.clearTimeout(timer);
  }, [wiretapQuery, loadWiretap]);

  // Live SignalR connection with initial retry backoff & StrictMode-safe cleanup
  useEffect(() => {
    let active = true;
    let retryTimer: number | null = null;
    let retryAttempt = 0;
    const retryDelays = [1500, 3000, 6000, 12000, 20000];
    const hubUrl = `${getApiBaseUrl()}/hubs/specter`;

    const connection: HubConnection = new HubConnectionBuilder()
      .withUrl(hubUrl)
      .withAutomaticReconnect([0, 2000, 5000, 10000])
      .configureLogging(LogLevel.Warning)
      .build();

    const onScanCompleted = (payload: unknown) => {
      if (!active) return;
      const timeTag = new Date().toLocaleTimeString();
      setLastSignalrEvent(`ScanCompleted @ ${timeTag}`);
      if (
        payload &&
        typeof payload === "object" &&
        "nodes" in payload &&
        "issues" in payload
      ) {
        const report = payload as ScanReportDto;
        setScanReport(report);
        setHealthOk(true);
        setHealthLabel("Daemon OK");
        setSelectedNodeId((prev) => {
          if (!prev) return null;
          const stillExists = report.nodes.some((n) => n.id === prev);
          if (!stillExists) {
            setBlastReport(null);
            setBlastError(null);
            return null;
          }
          return prev;
        });
      }
    };

    const onWiretapCaptured = (payload: unknown) => {
      if (!active) return;
      const timeTag = new Date().toLocaleTimeString();
      setLastSignalrEvent(`WiretapCaptured @ ${timeTag}`);
      if (
        payload &&
        typeof payload === "object" &&
        "id" in payload &&
        "pathAndQuery" in payload
      ) {
        const cassette = payload as WiretapCassetteDto;
        if (wiretapQueryRef.current.trim().length === 0) {
          setCassettes((prev) => {
            const withoutDup = prev.filter((c) => c.id !== cassette.id);
            return [cassette, ...withoutDup];
          });
        } else {
          void loadWiretap(wiretapQueryRef.current);
        }
      } else {
        void loadWiretap(wiretapQueryRef.current);
      }
    };

    const onReplayCompleted = (payload: unknown) => {
      if (!active) return;
      const timeTag = new Date().toLocaleTimeString();
      setLastSignalrEvent(`ReplayCompleted @ ${timeTag}`);
      if (
        payload &&
        typeof payload === "object" &&
        "cassetteId" in payload &&
        "welchPValue" in payload
      ) {
        setReplayResult(payload as ReplayComparisonDto);
      }
    };

    connection.on("ScanCompleted", onScanCompleted);
    connection.on("WiretapCaptured", onWiretapCaptured);
    connection.on("ReplayCompleted", onReplayCompleted);

    connection.onreconnecting(() => {
      if (active) setSignalrStatus("reconnecting");
    });

    connection.onreconnected(() => {
      if (!active) return;
      setSignalrStatus("connected");
      void refreshHealth();
      void loadWiretap(wiretapQueryRef.current);
    });

    connection.onclose(() => {
      if (active) {
        setSignalrStatus("disconnected");
        scheduleRetry();
      }
    });

    const clearRetryTimer = () => {
      if (retryTimer !== null) {
        window.clearTimeout(retryTimer);
        retryTimer = null;
      }
    };

    const startConnection = async () => {
      if (!active) return;
      clearRetryTimer();
      if (connection.state !== HubConnectionState.Disconnected) {
        return;
      }
      try {
        setSignalrStatus("connecting");
        await connection.start();
        if (
          active &&
          (connection.state as HubConnectionState) ===
            HubConnectionState.Connected
        ) {
          retryAttempt = 0;
          setSignalrStatus("connected");
        }
      } catch {
        if (active) {
          setSignalrStatus("disconnected");
          scheduleRetry();
        }
      }
    };

    function scheduleRetry() {
      if (!active || retryTimer !== null) return;
      const delay = retryDelays[Math.min(retryAttempt, retryDelays.length - 1)] ?? 20000;
      retryAttempt++;
      retryTimer = window.setTimeout(() => {
        retryTimer = null;
        void startConnection();
      }, delay);
    }

    signalrReconnectTriggerRef.current = () => {
      retryAttempt = 0;
      void startConnection();
    };

    void startConnection();

    return () => {
      active = false;
      clearRetryTimer();
      signalrReconnectTriggerRef.current = null;
      connection.off("ScanCompleted", onScanCompleted);
      connection.off("WiretapCaptured", onWiretapCaptured);
      connection.off("ReplayCompleted", onReplayCompleted);
      void connection.stop().catch(() => {});
    };
  }, [loadWiretap, refreshHealth]);

  const issueBreakdown = useMemo(() => {
    const issues = scanReport?.issues ?? [];
    let criticalOrError = 0;
    let warning = 0;
    let info = 0;
    for (const issue of issues) {
      const sev = normalizeSeverity(issue.severity);
      if (sev === "Critical" || sev === "Error") criticalOrError++;
      else if (sev === "Warning") warning++;
      else info++;
    }
    return { total: issues.length, criticalOrError, warning, info };
  }, [scanReport]);

  const impactedNodeIdSet = useMemo(() => {
    const set = new Set<string>();
    if (blastReport) {
      for (const n of blastReport.impactedNodes) {
        set.add(n.id);
      }
    }
    return set;
  }, [blastReport]);

  const riskScore = scanReport?.prRiskScore ?? 0;
  const riskColorClass =
    riskScore >= 75
      ? "text-rose-400"
      : riskScore >= 45
      ? "text-amber-400"
      : "text-emerald-400";
  const riskBarClass =
    riskScore >= 75
      ? "bg-rose-500"
      : riskScore >= 45
      ? "bg-amber-500"
      : "bg-emerald-500";

  const handleScanSubmit = (e: React.FormEvent) => {
    e.preventDefault();
    void runScan(repoInput);
  };

  return (
    <div className="min-h-screen bg-[#0A0D14] text-slate-100">
      {/* Top Tactical Command Bar */}
      <header className="sticky top-0 z-30 border-b border-[#1F293D] bg-[#0A0D14]/95 backdrop-blur-md">
        <div className="mx-auto flex max-w-[1600px] flex-col gap-3 px-4 py-3 lg:flex-row lg:items-center lg:justify-between">
          {/* Brand */}
          <div className="flex items-center gap-3">
            <div className="flex h-9 w-9 items-center justify-center rounded-lg border border-cyan-500/40 bg-cyan-500/10 shadow-[0_0_20px_rgba(6,182,212,0.15)]">
              <Terminal className="h-5 w-5 text-cyan-400" />
            </div>
            <div>
              <div className="flex items-center gap-2">
                <h1 className="text-base font-bold tracking-tight text-white">
                  SPECTER STUDIO
                </h1>
                <span className="rounded border border-cyan-500/30 bg-cyan-500/10 px-1.5 py-0.5 font-mono text-[10px] font-semibold text-cyan-300">
                  v1.0
                </span>
              </div>
              <p className="text-[11px] text-slate-400">
                Cross-Stack Semantic Hypergraph & Differential Wiretap
              </p>
            </div>
          </div>

          {/* 1-Click Repo Switcher & Scan Form */}
          <div className="flex flex-wrap items-center gap-2">
            <div className="flex items-center gap-1 rounded-lg border border-[#1F293D] bg-[#101521] p-1">
              {PRESET_REPOS.map((preset) => {
                const isActive =
                  activeRepoPath.toLowerCase() === preset.path.toLowerCase();
                return (
                  <button
                    key={preset.path}
                    type="button"
                    onClick={() => void runScan(preset.path)}
                    disabled={scanLoading}
                    className={`rounded-md px-2.5 py-1 font-mono text-[11px] font-medium transition ${
                      isActive
                        ? "bg-cyan-500/20 text-cyan-300 border border-cyan-500/40"
                        : "text-slate-400 hover:bg-[#161D2E] hover:text-slate-200 border border-transparent"
                    }`}
                  >
                    {preset.label}
                  </button>
                );
              })}
            </div>

            <form
              onSubmit={handleScanSubmit}
              className="flex items-center gap-1.5"
            >
              <div className="relative">
                <FolderGit2 className="pointer-events-none absolute left-2.5 top-1/2 h-3.5 w-3.5 -translate-y-1/2 text-slate-500" />
                <input
                  type="text"
                  value={repoInput}
                  onChange={(e) => setRepoInput(e.target.value)}
                  placeholder="samples/SampleCommerceRepo"
                  className="w-56 sm:w-72 rounded-lg border border-[#1F293D] bg-[#101521] py-1.5 pl-8 pr-3 font-mono text-xs text-slate-100 placeholder-slate-500 outline-none transition focus:border-cyan-500/70"
                />
              </div>
              <button
                type="submit"
                disabled={scanLoading}
                className="inline-flex items-center gap-1.5 rounded-lg bg-cyan-500 px-3 py-1.5 text-xs font-semibold text-slate-950 transition hover:bg-cyan-400 disabled:opacity-60"
              >
                {scanLoading ? (
                  <Loader2 className="h-3.5 w-3.5 animate-spin" />
                ) : (
                  <Play className="h-3.5 w-3.5" />
                )}
                Scan
              </button>
            </form>
          </div>

          {/* Live SignalR & Daemon Health Status */}
          <div className="flex flex-wrap items-center gap-2">
            {/* SignalR Indicator */}
            <button
              type="button"
              onClick={() => {
                if (signalrStatus === "disconnected") {
                  signalrReconnectTriggerRef.current?.();
                }
              }}
              title={
                signalrStatus === "disconnected"
                  ? "Click to reconnect SignalR hub /hubs/specter"
                  : lastSignalrEvent ?? "SignalR hub /hubs/specter"
              }
              className={`inline-flex items-center gap-1.5 rounded-lg border px-2.5 py-1 text-xs font-medium ${
                signalrStatus === "connected"
                  ? "border-emerald-500/35 bg-emerald-500/10 text-emerald-300"
                  : signalrStatus === "reconnecting" ||
                    signalrStatus === "connecting"
                  ? "border-amber-500/35 bg-amber-500/10 text-amber-300"
                  : "border-slate-700 bg-[#101521] text-slate-400 hover:border-cyan-500/50 hover:text-slate-200"
              }`}
            >
              {signalrStatus === "connected" ? (
                <>
                  <span className="relative flex h-2 w-2">
                    <span className="absolute inline-flex h-full w-full animate-ping rounded-full bg-emerald-400 opacity-75" />
                    <span className="relative inline-flex h-2 w-2 rounded-full bg-emerald-400" />
                  </span>
                  <Wifi className="h-3.5 w-3.5" />
                  <span>SignalR Live</span>
                </>
              ) : signalrStatus === "reconnecting" ||
                signalrStatus === "connecting" ? (
                <>
                  <Radio className="h-3.5 w-3.5 animate-pulse" />
                  <span>
                    {signalrStatus === "connecting"
                      ? "Connecting Hub"
                      : "Reconnecting"}
                  </span>
                </>
              ) : (
                <>
                  <WifiOff className="h-3.5 w-3.5" />
                  <span>SignalR Offline (Retry)</span>
                </>
              )}
            </button>

            {/* Daemon Health */}
            <button
              type="button"
              onClick={() => {
                void refreshHealth();
                void runScan(activeRepoPath);
              }}
              title="Check daemon health and re-scan"
              className={`inline-flex items-center gap-1.5 rounded-lg border px-2.5 py-1 text-xs font-medium transition ${
                healthOk === true
                  ? "border-cyan-500/30 bg-cyan-500/10 text-cyan-300 hover:bg-cyan-500/20"
                  : healthOk === false
                  ? "border-rose-500/40 bg-rose-500/15 text-rose-300 hover:bg-rose-500/25"
                  : "border-[#1F293D] bg-[#101521] text-slate-400"
              }`}
            >
              <Server className="h-3.5 w-3.5" />
              <span>{healthLabel}</span>
              <RefreshCw className="h-3 w-3 opacity-70" />
            </button>
          </div>
        </div>
      </header>

      <main className="mx-auto max-w-[1600px] space-y-4 px-4 py-4">
        {/* Error Banner if Daemon Scan Failed */}
        {scanError && (
          <div className="flex flex-wrap items-center justify-between gap-3 rounded-xl border border-rose-500/40 bg-rose-950/25 px-4 py-3 text-xs text-rose-200">
            <div className="flex items-center gap-2">
              <AlertTriangle className="h-4 w-4 shrink-0 text-rose-400" />
              <span>
                <strong>Scan error:</strong> {scanError} — ensure Specter Daemon is running at{" "}
                <code className="rounded bg-rose-950/60 px-1.5 py-0.5 font-mono text-rose-100">
                  {getApiBaseUrl()}
                </code>
              </span>
            </div>
            <button
              type="button"
              onClick={() => void runScan(activeRepoPath)}
              className="rounded-lg border border-rose-400/40 bg-rose-500/20 px-3 py-1 font-medium text-rose-100 hover:bg-rose-500/30"
            >
              Retry Scan
            </button>
          </div>
        )}

        {/* KPI Strip */}
        <section className="grid grid-cols-1 gap-3 sm:grid-cols-2 lg:grid-cols-4">
          {/* KPI 1: PR Risk Score */}
          <div className="rounded-xl border border-[#1F293D] bg-[#101521] p-4">
            <div className="flex items-center justify-between">
              <span className="text-xs font-medium uppercase tracking-wider text-slate-400">
                PR Risk Score
              </span>
              {riskScore >= 45 ? (
                <ShieldAlert className={`h-4 w-4 ${riskColorClass}`} />
              ) : (
                <ShieldCheck className="h-4 w-4 text-emerald-400" />
              )}
            </div>
            <div className="mt-2 flex items-baseline gap-2">
              <span className={`font-mono text-2xl font-bold ${riskColorClass}`}>
                {scanReport ? scanReport.prRiskScore : "--"}
              </span>
              <span className="font-mono text-xs text-slate-500">/ 100</span>
            </div>
            <div className="mt-2.5 h-1.5 w-full overflow-hidden rounded-full bg-[#1A2233]">
              <div
                className={`h-full transition-all duration-300 ${riskBarClass}`}
                style={{
                  width: `${
                    riskScore === 0 ? 0 : Math.min(100, Math.max(2, riskScore))
                  }%`,
                }}
              />
            </div>
          </div>

          {/* KPI 2: Cross-Stack Diagnostics */}
          <div className="rounded-xl border border-[#1F293D] bg-[#101521] p-4">
            <div className="flex items-center justify-between">
              <span className="text-xs font-medium uppercase tracking-wider text-slate-400">
                Diagnostics
              </span>
              <AlertTriangle className="h-4 w-4 text-amber-400" />
            </div>
            <div className="mt-2 flex items-baseline gap-3">
              <span className="font-mono text-2xl font-bold text-white">
                {scanReport ? issueBreakdown.total : "--"}
              </span>
              {scanReport && (
                <div className="flex items-center gap-2 font-mono text-[11px]">
                  <span className="text-rose-400">
                    {issueBreakdown.criticalOrError} err
                  </span>
                  <span className="text-amber-400">
                    {issueBreakdown.warning} warn
                  </span>
                </div>
              )}
            </div>
            <p className="mt-2 text-[11px] text-slate-500">
              SQL ↔ Dapper ↔ C# ↔ TypeScript rules (SPC001–SPC010)
            </p>
          </div>

          {/* KPI 3: Hypergraph Topology */}
          <div className="rounded-xl border border-[#1F293D] bg-[#101521] p-4">
            <div className="flex items-center justify-between">
              <span className="text-xs font-medium uppercase tracking-wider text-slate-400">
                Hypergraph Nodes
              </span>
              <Network className="h-4 w-4 text-cyan-400" />
            </div>
            <div className="mt-2 flex items-baseline gap-3">
              <span className="font-mono text-2xl font-bold text-white">
                {scanReport ? scanReport.nodes.length : "--"}
              </span>
              {scanReport && (
                <span className="font-mono text-xs text-slate-400">
                  {scanReport.edges.length} directed edges
                </span>
              )}
            </div>
            <p className="mt-2 truncate font-mono text-[11px] text-slate-500">
              {scanReport
                ? `${scanReport.totalFilesScanned} files indexed`
                : "Awaiting scan"}
            </p>
          </div>

          {/* KPI 4: Architectural Cycles */}
          <div className="rounded-xl border border-[#1F293D] bg-[#101521] p-4">
            <div className="flex items-center justify-between">
              <span className="text-xs font-medium uppercase tracking-wider text-slate-400">
                Tarjan Cycles
              </span>
              <GitBranch
                className={`h-4 w-4 ${
                  (scanReport?.cycles.length ?? 0) > 0
                    ? "text-rose-400"
                    : "text-emerald-400"
                }`}
              />
            </div>
            <div className="mt-2 flex items-baseline gap-3">
              <span
                className={`font-mono text-2xl font-bold ${
                  (scanReport?.cycles.length ?? 0) > 0
                    ? "text-rose-400"
                    : "text-emerald-400"
                }`}
              >
                {scanReport ? scanReport.cycles.length : "--"}
              </span>
              <span className="font-mono text-xs text-slate-400">SCCs</span>
            </div>
            <p className="mt-2 truncate font-mono text-[11px] text-slate-500">
              {lastSignalrEvent
                ? `Live: ${lastSignalrEvent}`
                : scanReport
                ? `Scanned ${new Date(scanReport.scannedAtUtc).toLocaleTimeString()}`
                : "No cycle data yet"}
            </p>
          </div>
        </section>

        {/* Studio Navigation Tabs */}
        <div className="flex flex-wrap items-center justify-between gap-3 border-b border-[#1F293D] pb-2">
          <nav className="flex flex-wrap items-center gap-2" aria-label="Studio Sections">
            <button
              type="button"
              onClick={() => setActiveTab("lineage")}
              className={`inline-flex items-center gap-2 rounded-lg border px-3.5 py-2 text-xs font-semibold transition ${
                activeTab === "lineage"
                  ? "border-cyan-500/60 bg-cyan-500/15 text-cyan-200"
                  : "border-[#1F293D] bg-[#101521] text-slate-400 hover:text-slate-200"
              }`}
            >
              <Network className="h-4 w-4" />
              Lineage Hypergraph & Blast Radius
            </button>

            <button
              type="button"
              onClick={() => setActiveTab("diagnostics")}
              className={`inline-flex items-center gap-2 rounded-lg border px-3.5 py-2 text-xs font-semibold transition ${
                activeTab === "diagnostics"
                  ? "border-cyan-500/60 bg-cyan-500/15 text-cyan-200"
                  : "border-[#1F293D] bg-[#101521] text-slate-400 hover:text-slate-200"
              }`}
            >
              <Layers className="h-4 w-4" />
              Diagnostics Explorer
              <span
                className={`rounded-full px-1.5 py-0.5 font-mono text-[10px] ${
                  issueBreakdown.criticalOrError > 0
                    ? "bg-rose-500/20 text-rose-300"
                    : "bg-slate-800 text-slate-300"
                }`}
              >
                {issueBreakdown.total}
              </span>
            </button>

            <button
              type="button"
              onClick={() => setActiveTab("wiretap")}
              className={`inline-flex items-center gap-2 rounded-lg border px-3.5 py-2 text-xs font-semibold transition ${
                activeTab === "wiretap"
                  ? "border-cyan-500/60 bg-cyan-500/15 text-cyan-200"
                  : "border-[#1F293D] bg-[#101521] text-slate-400 hover:text-slate-200"
              }`}
            >
              <Activity className="h-4 w-4" />
              Wiretap & Differential Replay
              <span className="rounded-full bg-slate-800 px-1.5 py-0.5 font-mono text-[10px] text-slate-300">
                {cassettes.length}
              </span>
            </button>
          </nav>

          {scanReport && (
            <div className="flex items-center gap-2 font-mono text-[11px] text-slate-400">
              <Zap className="h-3.5 w-3.5 text-cyan-400" />
              <span>Target:</span>
              <code className="rounded border border-[#1F293D] bg-[#101521] px-2 py-0.5 text-slate-200">
                {scanReport.repoPath}
              </code>
            </div>
          )}
        </div>

        {/* Active View Content */}
        {activeTab === "lineage" && (
          <section className="grid grid-cols-1 gap-4 lg:grid-cols-12">
            <div className="h-[580px] lg:col-span-8">
              <LineageCanvasGraph
                nodes={scanReport?.nodes ?? []}
                edges={scanReport?.edges ?? []}
                selectedNodeId={selectedNodeId}
                impactedNodeIds={impactedNodeIdSet}
                onSelectNode={handleSelectGraphNode}
              />
            </div>

            <div className="h-[580px] lg:col-span-4">
              <BlastRadiusPanel
                nodes={scanReport?.nodes ?? []}
                selectedNodeId={selectedNodeId}
                report={blastReport}
                loading={blastLoading}
                error={blastError}
                onSelectNodeId={(nodeId) => void triggerBlastRadius(nodeId)}
              />
            </div>
          </section>
        )}

        {activeTab === "diagnostics" && (
          <section>
            <DiagnosticsExplorer
              issues={scanReport?.issues ?? []}
              nodes={scanReport?.nodes ?? []}
              onInspectNode={handleInspectNodeFromDiagnostic}
            />
          </section>
        )}

        {activeTab === "wiretap" && (
          <section>
            <WiretapDiffPanel
              cassettes={cassettes}
              selectedCassetteId={selectedCassetteId}
              searchQuery={wiretapQuery}
              loadingList={wiretapLoading}
              replayResult={replayResult}
              replayLoading={replayLoading}
              replayError={replayError}
              recordLoading={recordLoading}
              recordError={recordError}
              onSearchChange={setWiretapQuery}
              onRefresh={() => void loadWiretap(wiretapQuery)}
              onSelectCassette={setSelectedCassetteId}
              onRecordCassette={handleRecordCassette}
              onRunReplay={handleRunReplay}
            />
          </section>
        )}
      </main>
    </div>
  );
}
