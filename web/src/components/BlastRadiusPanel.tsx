"use client";

import React, { useMemo } from "react";
import {
  AlertTriangle,
  ArrowRight,
  CheckCircle2,
  Crosshair,
  FileCode2,
  GitBranch,
  Globe,
  Loader2,
  RefreshCw,
  ShieldAlert,
  Zap,
} from "lucide-react";
import {
  LAYER_META,
  formatShortPath,
  normalizeLayer,
  type BlastRadiusReport,
  type HypergraphNode,
} from "@/lib/types";

interface BlastRadiusPanelProps {
  nodes: HypergraphNode[];
  selectedNodeId: string | null;
  report: BlastRadiusReport | null;
  loading: boolean;
  error: string | null;
  onSelectNodeId: (nodeId: string) => void;
}

function getRiskTier(score: number): {
  label: string;
  textClass: string;
  barClass: string;
  badgeClass: string;
} {
  if (score >= 80) {
    return {
      label: "CRITICAL",
      textClass: "text-rose-400",
      barClass: "bg-gradient-to-r from-red-500 to-rose-500",
      badgeClass: "border-rose-500/40 bg-rose-500/15 text-rose-300",
    };
  }
  if (score >= 55) {
    return {
      label: "HIGH",
      textClass: "text-orange-400",
      barClass: "bg-gradient-to-r from-amber-500 to-orange-500",
      badgeClass: "border-orange-500/40 bg-orange-500/15 text-orange-300",
    };
  }
  if (score >= 25) {
    return {
      label: "MODERATE",
      textClass: "text-amber-400",
      barClass: "bg-gradient-to-r from-yellow-500 to-amber-500",
      badgeClass: "border-amber-500/40 bg-amber-500/15 text-amber-300",
    };
  }
  return {
    label: "LOW",
    textClass: "text-emerald-400",
    barClass: "bg-gradient-to-r from-cyan-500 to-emerald-500",
    badgeClass: "border-emerald-500/40 bg-emerald-500/15 text-emerald-300",
  };
}

export default function BlastRadiusPanel({
  nodes,
  selectedNodeId,
  report,
  loading,
  error,
  onSelectNodeId,
}: BlastRadiusPanelProps) {
  const sortedNodes = useMemo(() => {
    return [...nodes].sort((a, b) => {
      if (a.hasError !== b.hasError) return a.hasError ? -1 : 1;
      if (b.downstreamDependents !== a.downstreamDependents) {
        return b.downstreamDependents - a.downstreamDependents;
      }
      return b.fragilityPageRank - a.fragilityPageRank;
    });
  }, [nodes]);

  const nodeById = useMemo(() => {
    const map = new Map<string, HypergraphNode>();
    for (const n of nodes) {
      map.set(n.id, n);
    }
    return map;
  }, [nodes]);

  const targetNode = selectedNodeId ? nodeById.get(selectedNodeId) ?? null : null;
  const quickPickNodes = sortedNodes.slice(0, 5);
  const score = report?.riskScore0To100 ?? 0;
  const tier = getRiskTier(score);

  return (
    <div className="flex h-full flex-col rounded-xl border border-[#1F293D] bg-[#101521]">
      {/* Panel Header */}
      <div className="border-b border-[#1F293D] p-4">
        <div className="flex items-start justify-between gap-2">
          <div>
            <div className="flex items-center gap-2">
              <Zap className="h-4 w-4 text-orange-400" />
              <h2 className="text-sm font-semibold text-slate-100">
                Blast Radius Simulator
              </h2>
            </div>
            <p className="mt-0.5 text-xs text-slate-400">
              What breaks if I change this symbol?
            </p>
          </div>
          {loading && (
            <span className="inline-flex items-center gap-1.5 rounded-md border border-cyan-500/30 bg-cyan-500/10 px-2 py-1 text-[11px] font-medium text-cyan-300">
              <Loader2 className="h-3 w-3 animate-spin" />
              Tracing...
            </span>
          )}
        </div>

        {/* Symbol Selector Dropdown */}
        <div className="mt-3 flex items-center gap-2">
          <div className="relative flex-1">
            <select
              aria-label="Select target symbol for blast radius"
              value={selectedNodeId ?? ""}
              onChange={(e) => {
                if (e.target.value) {
                  onSelectNodeId(e.target.value);
                }
              }}
              disabled={nodes.length === 0}
              className="w-full rounded-lg border border-[#1F293D] bg-[#0A0D14] px-3 py-2 font-mono text-xs text-slate-200 outline-none transition focus:border-cyan-500/70 disabled:opacity-50"
            >
              <option value="" className="bg-[#0A0D14]">
                {nodes.length === 0
                  ? "No symbols available (scan repository first)"
                  : "Select a symbol or click a node on the graph..."}
              </option>
              {sortedNodes.map((n) => {
                const layer = normalizeLayer(n.layer);
                return (
                  <option key={n.id} value={n.id} className="bg-[#0A0D14]">
                    [{LAYER_META[layer].shortLabel}] {n.label}{" "}
                    {n.hasError ? "(!)" : ""} · deps:{n.downstreamDependents}
                  </option>
                );
              })}
            </select>
          </div>
          {selectedNodeId && (
            <button
              type="button"
              onClick={() => onSelectNodeId(selectedNodeId)}
              disabled={loading}
              title="Recalculate blast radius"
              className="rounded-lg border border-[#1F293D] bg-[#0A0D14] p-2 text-slate-300 transition hover:border-cyan-500/60 hover:text-white disabled:opacity-50"
            >
              <RefreshCw
                className={`h-3.5 w-3.5 ${loading ? "animate-spin" : ""}`}
              />
            </button>
          )}
        </div>
      </div>

      {/* Body */}
      <div className="flex-1 overflow-y-auto p-4 space-y-4">
        {error && (
          <div className="rounded-lg border border-red-500/40 bg-red-950/30 p-3 text-xs text-red-200">
            <div className="flex items-center gap-1.5 font-semibold text-red-300">
              <AlertTriangle className="h-3.5 w-3.5" />
              Blast Radius Error
            </div>
            <p className="mt-1">{error}</p>
          </div>
        )}

        {!selectedNodeId && !report && (
          <div className="rounded-xl border border-dashed border-[#27334A] bg-[#0A0D14]/60 p-5">
            <div className="flex items-center gap-2 text-xs font-medium text-slate-200">
              <Crosshair className="h-4 w-4 text-cyan-400" />
              Click any node in the Hypergraph or pick a high-fragility symbol:
            </div>
            {quickPickNodes.length > 0 ? (
              <div className="mt-3 flex flex-wrap gap-2">
                {quickPickNodes.map((n) => {
                  const layer = normalizeLayer(n.layer);
                  const meta = LAYER_META[layer];
                  return (
                    <button
                      key={n.id}
                      type="button"
                      onClick={() => onSelectNodeId(n.id)}
                      className="flex items-center gap-1.5 rounded-lg border border-[#1F293D] bg-[#101521] px-2.5 py-1.5 text-left transition hover:border-cyan-500/50 hover:bg-[#161D2E]"
                    >
                      <span
                        className="h-2 w-2 rounded-full"
                        style={{
                          backgroundColor: n.hasError ? "#EF4444" : meta.color,
                        }}
                      />
                      <span className="font-mono text-xs text-slate-200">
                        {n.label}
                      </span>
                      <span className="font-mono text-[10px] text-slate-500">
                        {meta.shortLabel}
                      </span>
                    </button>
                  );
                })}
              </div>
            ) : (
              <p className="mt-2 text-xs text-slate-500">
                Scan a repository to populate the symbol graph.
              </p>
            )}
          </div>
        )}

        {report && (
          <>
            {/* Target Summary + Risk Gauge */}
            <div className="rounded-xl border border-[#1F293D] bg-[#0A0D14] p-4">
              <div className="flex items-start justify-between gap-2">
                <div className="min-w-0">
                  <div className="text-[10px] font-mono uppercase tracking-wider text-slate-500">
                    Target Symbol
                  </div>
                  <div className="mt-0.5 truncate font-mono text-sm font-semibold text-white">
                    {targetNode?.label ?? report.targetNodeId}
                  </div>
                  {targetNode && (
                    <div className="mt-1 flex flex-wrap items-center gap-2 text-[11px] text-slate-400">
                      <span
                        className={`rounded border px-1.5 py-0.5 font-mono text-[10px] ${
                          LAYER_META[normalizeLayer(targetNode.layer)].borderClass
                        } ${
                          LAYER_META[normalizeLayer(targetNode.layer)].bgClass
                        } ${
                          LAYER_META[normalizeLayer(targetNode.layer)].textClass
                        }`}
                      >
                        {LAYER_META[normalizeLayer(targetNode.layer)].label}
                      </span>
                      <span className="font-mono truncate">
                        {formatShortPath(targetNode.filePath)}:
                        {targetNode.lineNumber}
                      </span>
                    </div>
                  )}
                </div>

                <div className="text-right shrink-0">
                  <div className={`font-mono text-2xl font-bold ${tier.textClass}`}>
                    {report.riskScore0To100}
                    <span className="text-xs font-normal text-slate-500">
                      /100
                    </span>
                  </div>
                  <span
                    className={`mt-0.5 inline-block rounded border px-1.5 py-0.5 font-mono text-[10px] font-semibold ${tier.badgeClass}`}
                  >
                    {tier.label} RISK
                  </span>
                </div>
              </div>

              {/* Risk Meter Bar */}
              <div className="mt-3 h-2 w-full overflow-hidden rounded-full bg-[#161D2E]">
                <div
                  className={`h-full transition-all duration-300 ${tier.barClass}`}
                  style={{
                    width: `${
                      report.riskScore0To100 === 0
                        ? 0
                        : Math.max(4, Math.min(100, report.riskScore0To100))
                    }%`,
                  }}
                />
              </div>

              {/* Mini Counters */}
              <div className="mt-3 grid grid-cols-4 gap-2 text-center">
                <div className="rounded-lg border border-[#1B2436] bg-[#101521] px-2 py-1.5">
                  <div className="font-mono text-sm font-bold text-slate-100">
                    {report.impactedNodes.length}
                  </div>
                  <div className="text-[10px] text-slate-400">Nodes</div>
                </div>
                <div className="rounded-lg border border-[#1B2436] bg-[#101521] px-2 py-1.5">
                  <div className="font-mono text-sm font-bold text-violet-300">
                    {report.impactedEndpoints.length}
                  </div>
                  <div className="text-[10px] text-slate-400">Endpoints</div>
                </div>
                <div className="rounded-lg border border-[#1B2436] bg-[#101521] px-2 py-1.5">
                  <div className="font-mono text-sm font-bold text-amber-300">
                    {report.impactedTsFiles.length}
                  </div>
                  <div className="text-[10px] text-slate-400">TS Files</div>
                </div>
                <div className="rounded-lg border border-[#1B2436] bg-[#101521] px-2 py-1.5">
                  <div className="font-mono text-sm font-bold text-cyan-300">
                    {report.detectedCycles.length}
                  </div>
                  <div className="text-[10px] text-slate-400">Cycles</div>
                </div>
              </div>
            </div>

            {/* Impacted Endpoints */}
            <div>
              <h3 className="flex items-center gap-1.5 text-xs font-semibold uppercase tracking-wider text-slate-300">
                <Globe className="h-3.5 w-3.5 text-violet-400" />
                Impacted Endpoints ({report.impactedEndpoints.length})
              </h3>
              {report.impactedEndpoints.length === 0 ? (
                <p className="mt-1.5 rounded-lg border border-[#1B2436] bg-[#0A0D14]/60 px-3 py-2 text-xs text-slate-500">
                  No HTTP endpoints transitively depend on this symbol.
                </p>
              ) : (
                <ul className="mt-1.5 space-y-1">
                  {report.impactedEndpoints.map((ep, idx) => (
                    <li
                      key={`${ep}-${idx}`}
                      className="flex items-center gap-2 rounded-lg border border-violet-500/25 bg-violet-950/15 px-3 py-1.5 font-mono text-xs text-violet-200"
                    >
                      <ArrowRight className="h-3 w-3 shrink-0 text-violet-400" />
                      <span className="truncate">{ep}</span>
                    </li>
                  ))}
                </ul>
              )}
            </div>

            {/* Impacted TypeScript Files */}
            <div>
              <h3 className="flex items-center gap-1.5 text-xs font-semibold uppercase tracking-wider text-slate-300">
                <FileCode2 className="h-3.5 w-3.5 text-amber-400" />
                Impacted TypeScript Files ({report.impactedTsFiles.length})
              </h3>
              {report.impactedTsFiles.length === 0 ? (
                <p className="mt-1.5 rounded-lg border border-[#1B2436] bg-[#0A0D14]/60 px-3 py-2 text-xs text-slate-500">
                  No TypeScript modules impacted downstream.
                </p>
              ) : (
                <ul className="mt-1.5 space-y-1">
                  {report.impactedTsFiles.map((tsFile, idx) => (
                    <li
                      key={`${tsFile}-${idx}`}
                      title={tsFile}
                      className="flex items-center gap-2 rounded-lg border border-amber-500/25 bg-amber-950/15 px-3 py-1.5 font-mono text-xs text-amber-200"
                    >
                      <FileCode2 className="h-3 w-3 shrink-0 text-amber-400" />
                      <span className="truncate">{formatShortPath(tsFile)}</span>
                    </li>
                  ))}
                </ul>
              )}
            </div>

            {/* Impacted Nodes */}
            <div>
              <h3 className="flex items-center gap-1.5 text-xs font-semibold uppercase tracking-wider text-slate-300">
                <GitBranch className="h-3.5 w-3.5 text-cyan-400" />
                Impacted Hypergraph Nodes ({report.impactedNodes.length})
              </h3>
              {report.impactedNodes.length === 0 ? (
                <p className="mt-1.5 rounded-lg border border-[#1B2436] bg-[#0A0D14]/60 px-3 py-2 text-xs text-slate-500">
                  Leaf node — zero downstream nodes impacted.
                </p>
              ) : (
                <div className="mt-1.5 max-h-52 space-y-1.5 overflow-y-auto pr-1">
                  {report.impactedNodes.map((node) => {
                    const layer = normalizeLayer(node.layer);
                    const meta = LAYER_META[layer];
                    return (
                      <button
                        key={node.id}
                        type="button"
                        onClick={() => onSelectNodeId(node.id)}
                        className="flex w-full items-center justify-between gap-2 rounded-lg border border-[#1B2436] bg-[#0A0D14] px-3 py-2 text-left transition hover:border-cyan-500/40 hover:bg-[#141B2B]"
                      >
                        <div className="min-w-0 flex-1">
                          <div className="flex items-center gap-1.5">
                            <span
                              className="h-2 w-2 shrink-0 rounded-full"
                              style={{
                                backgroundColor: node.hasError
                                  ? "#EF4444"
                                  : meta.color,
                              }}
                            />
                            <span className="truncate font-mono text-xs font-medium text-slate-200">
                              {node.label}
                            </span>
                            {node.hasError && (
                              <ShieldAlert className="h-3 w-3 shrink-0 text-red-400" />
                            )}
                          </div>
                          <div className="mt-0.5 truncate font-mono text-[10px] text-slate-500">
                            {formatShortPath(node.filePath)}:{node.lineNumber}
                          </div>
                        </div>
                        <div className="shrink-0 text-right">
                          <span
                            className={`rounded border px-1.5 py-0.5 font-mono text-[10px] ${meta.borderClass} ${meta.bgClass} ${meta.textClass}`}
                          >
                            {meta.shortLabel}
                          </span>
                          <div className="mt-0.5 font-mono text-[10px] text-slate-500">
                            PR {node.fragilityPageRank.toFixed(3)}
                          </div>
                        </div>
                      </button>
                    );
                  })}
                </div>
              )}
            </div>

            {/* Detected Cycles */}
            <div>
              <h3 className="flex items-center gap-1.5 text-xs font-semibold uppercase tracking-wider text-slate-300">
                <AlertTriangle className="h-3.5 w-3.5 text-rose-400" />
                Detected Cycles ({report.detectedCycles.length})
              </h3>
              {report.detectedCycles.length === 0 ? (
                <div className="mt-1.5 flex items-center gap-2 rounded-lg border border-emerald-500/20 bg-emerald-950/15 px-3 py-2 text-xs text-emerald-300">
                  <CheckCircle2 className="h-3.5 w-3.5 shrink-0" />
                  No Tarjan strongly connected cycles along this impact graph.
                </div>
              ) : (
                <div className="mt-1.5 space-y-2">
                  {report.detectedCycles.map((cycle, idx) => (
                    <div
                      key={idx}
                      className="rounded-lg border border-rose-500/30 bg-rose-950/20 p-2.5 font-mono text-[11px] text-rose-200"
                    >
                      {cycle.map((nodeId, stepIdx) => {
                        const label = nodeById.get(nodeId)?.label ?? nodeId;
                        return (
                          <React.Fragment key={`${nodeId}-${stepIdx}`}>
                            <span className="rounded bg-rose-500/15 px-1.5 py-0.5">
                              {label}
                            </span>
                            {stepIdx < cycle.length - 1 && (
                              <span className="mx-1 text-rose-400">→</span>
                            )}
                          </React.Fragment>
                        );
                      })}
                    </div>
                  ))}
                </div>
              )}
            </div>
          </>
        )}
      </div>
    </div>
  );
}
