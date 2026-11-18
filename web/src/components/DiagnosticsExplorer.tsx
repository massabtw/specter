"use client";

import React, { useMemo, useState } from "react";
import {
  AlertCircle,
  AlertTriangle,
  Code2,
  Crosshair,
  FileCode,
  Filter,
  Info,
  Search,
  ShieldAlert,
  Sparkles,
  Wrench,
  X,
} from "lucide-react";
import {
  ISSUE_SEVERITIES,
  LAYER_META,
  RULE_CODES,
  SEVERITY_META,
  STACK_LAYERS,
  extractRuleCode,
  formatShortPath,
  normalizeLayer,
  normalizeSeverity,
  type DiagnosticIssue,
  type HypergraphNode,
  type IssueSeverity,
  type StackLayer,
} from "@/lib/types";

interface DiagnosticsExplorerProps {
  issues: DiagnosticIssue[];
  nodes: HypergraphNode[];
  onInspectNode?: (nodeId: string) => void;
}

function SeverityIcon({ severity }: { severity: IssueSeverity }) {
  switch (severity) {
    case "Critical":
      return <ShieldAlert className="h-3.5 w-3.5 text-rose-400" />;
    case "Error":
      return <AlertCircle className="h-3.5 w-3.5 text-red-400" />;
    case "Warning":
      return <AlertTriangle className="h-3.5 w-3.5 text-amber-400" />;
    case "Info":
      return <Info className="h-3.5 w-3.5 text-sky-400" />;
  }
}

export default function DiagnosticsExplorer({
  issues,
  nodes,
  onInspectNode,
}: DiagnosticsExplorerProps) {
  const [searchText, setSearchText] = useState("");
  const [selectedRule, setSelectedRule] = useState<string>("ALL");
  const [selectedLayer, setSelectedLayer] = useState<StackLayer | "ALL">("ALL");
  const [selectedSeverity, setSelectedSeverity] = useState<IssueSeverity | "ALL">(
    "ALL"
  );

  const ruleCounts = useMemo(() => {
    const counts = new Map<string, number>();
    for (const issue of issues) {
      const code = extractRuleCode(issue.ruleId);
      counts.set(code, (counts.get(code) ?? 0) + 1);
    }
    return counts;
  }, [issues]);

  const severityCounts = useMemo(() => {
    const counts = new Map<IssueSeverity, number>();
    for (const issue of issues) {
      const sev = normalizeSeverity(issue.severity);
      counts.set(sev, (counts.get(sev) ?? 0) + 1);
    }
    return counts;
  }, [issues]);

  const layerCounts = useMemo(() => {
    const counts = new Map<StackLayer, number>();
    for (const issue of issues) {
      const layer = normalizeLayer(issue.layer);
      counts.set(layer, (counts.get(layer) ?? 0) + 1);
    }
    return counts;
  }, [issues]);

  const filteredIssues = useMemo(() => {
    const needle = searchText.trim().toLowerCase();
    return issues
      .filter((issue) => {
        const code = extractRuleCode(issue.ruleId);
        if (
          selectedRule !== "ALL" &&
          code !== selectedRule &&
          !issue.ruleId.toUpperCase().startsWith(selectedRule)
        ) {
          return false;
        }

        const layer = normalizeLayer(issue.layer);
        if (selectedLayer !== "ALL" && layer !== selectedLayer) {
          return false;
        }

        const severity = normalizeSeverity(issue.severity);
        if (selectedSeverity !== "ALL" && severity !== selectedSeverity) {
          return false;
        }

        if (needle.length > 0) {
          const haystack = [
            issue.ruleId,
            issue.title,
            issue.filePath,
            String(issue.lineNumber),
            issue.codeSnippet,
            issue.rootCause,
            issue.suggestedFix,
            issue.relatedSymbol ?? "",
          ]
            .join(" ")
            .toLowerCase();
          if (!haystack.includes(needle)) {
            return false;
          }
        }

        return true;
      })
      .sort((a, b) => {
        const rankDiff =
          SEVERITY_META[normalizeSeverity(b.severity)].rank -
          SEVERITY_META[normalizeSeverity(a.severity)].rank;
        if (rankDiff !== 0) return rankDiff;
        const pathDiff = a.filePath.localeCompare(b.filePath);
        if (pathDiff !== 0) return pathDiff;
        return a.lineNumber - b.lineNumber;
      });
  }, [issues, searchText, selectedRule, selectedLayer, selectedSeverity]);

  const nodeLookup = useMemo(() => {
    const byId = new Map<string, string>();
    const byLabel = new Map<string, string>();
    const byPath = new Map<string, { id: string; lineNumber: number }[]>();
    const entries: { id: string; labelLower: string }[] = [];

    for (const n of nodes) {
      const idLower = n.id.toLowerCase();
      const labelLower = n.label.toLowerCase();
      const normPath = n.filePath.replace(/\\/g, "/").toLowerCase();

      if (!byId.has(idLower)) byId.set(idLower, n.id);
      if (!byLabel.has(labelLower)) byLabel.set(labelLower, n.id);

      let pathList = byPath.get(normPath);
      if (!pathList) {
        pathList = [];
        byPath.set(normPath, pathList);
      }
      pathList.push({ id: n.id, lineNumber: n.lineNumber });
      entries.push({ id: n.id, labelLower });
    }

    return { byId, byLabel, byPath, entries };
  }, [nodes]);

  const findMatchingNodeId = (issue: DiagnosticIssue): string | null => {
    if (nodes.length === 0) return null;
    const symbol = issue.relatedSymbol?.trim().toLowerCase();
    if (symbol) {
      const exactId = nodeLookup.byId.get(symbol);
      if (exactId) return exactId;

      const exactLabel = nodeLookup.byLabel.get(symbol);
      if (exactLabel) return exactLabel;
    }

    const issuePath = issue.filePath.replace(/\\/g, "/").toLowerCase();
    const pathCandidates = nodeLookup.byPath.get(issuePath);
    if (pathCandidates && pathCandidates.length > 0) {
      const nearLine = pathCandidates.find(
        (c) => Math.abs(c.lineNumber - issue.lineNumber) <= 5
      );
      if (nearLine) return nearLine.id;
      return pathCandidates[0]?.id ?? null;
    }

    if (symbol && symbol.length >= 3) {
      const partial = nodeLookup.entries.find((e) =>
        e.labelLower.includes(symbol)
      );
      if (partial) return partial.id;
    }

    return null;
  };

  const hasActiveFilter =
    searchText.trim().length > 0 ||
    selectedRule !== "ALL" ||
    selectedLayer !== "ALL" ||
    selectedSeverity !== "ALL";

  const resetFilters = () => {
    setSearchText("");
    setSelectedRule("ALL");
    setSelectedLayer("ALL");
    setSelectedSeverity("ALL");
  };

  return (
    <div className="flex flex-col gap-4">
      {/* Filter Toolbar */}
      <div className="rounded-xl border border-[#1F293D] bg-[#101521] p-4">
        <div className="flex flex-col gap-3 lg:flex-row lg:items-center lg:justify-between">
          {/* Search Input */}
          <div className="relative flex-1 max-w-xl">
            <Search className="pointer-events-none absolute left-3 top-1/2 h-4 w-4 -translate-y-1/2 text-slate-500" />
            <input
              type="text"
              value={searchText}
              onChange={(e) => setSearchText(e.target.value)}
              placeholder="Search ruleId, file path, symbol, snippet, root cause or fix..."
              className="w-full rounded-lg border border-[#1F293D] bg-[#0A0D14] py-2 pl-9 pr-9 text-sm text-slate-100 placeholder-slate-500 outline-none transition focus:border-cyan-500/70"
            />
            {searchText.length > 0 && (
              <button
                type="button"
                onClick={() => setSearchText("")}
                className="absolute right-2.5 top-1/2 -translate-y-1/2 rounded p-0.5 text-slate-500 hover:text-slate-200"
                title="Clear search"
              >
                <X className="h-3.5 w-3.5" />
              </button>
            )}
          </div>

          {/* Layer & Severity Dropdowns / Summary */}
          <div className="flex flex-wrap items-center gap-2">
            <div className="flex items-center gap-1.5 rounded-lg border border-[#1F293D] bg-[#0A0D14] px-2.5 py-1.5">
              <Filter className="h-3.5 w-3.5 text-slate-500" />
              <select
                aria-label="Filter by Stack Layer"
                value={selectedLayer}
                onChange={(e) =>
                  setSelectedLayer(e.target.value as StackLayer | "ALL")
                }
                className="bg-transparent text-xs font-medium text-slate-200 outline-none"
              >
                <option value="ALL" className="bg-[#101521]">
                  All Layers ({issues.length})
                </option>
                {STACK_LAYERS.map((layer) => (
                  <option key={layer} value={layer} className="bg-[#101521]">
                    {LAYER_META[layer].label} ({layerCounts.get(layer) ?? 0})
                  </option>
                ))}
              </select>
            </div>

            {/* Severity Pills */}
            <div className="flex flex-wrap items-center gap-1">
              <button
                type="button"
                onClick={() => setSelectedSeverity("ALL")}
                className={`rounded-lg border px-2.5 py-1.5 text-xs font-medium transition ${
                  selectedSeverity === "ALL"
                    ? "border-cyan-500/60 bg-cyan-500/15 text-cyan-300"
                    : "border-[#1F293D] bg-[#0A0D14] text-slate-400 hover:text-slate-200"
                }`}
              >
                All ({issues.length})
              </button>
              {ISSUE_SEVERITIES.map((sev) => {
                const count = severityCounts.get(sev) ?? 0;
                const meta = SEVERITY_META[sev];
                const active = selectedSeverity === sev;
                return (
                  <button
                    key={sev}
                    type="button"
                    onClick={() =>
                      setSelectedSeverity(active ? "ALL" : sev)
                    }
                    className={`flex items-center gap-1.5 rounded-lg border px-2.5 py-1.5 text-xs font-medium transition ${
                      active
                        ? `${meta.borderClass} ${meta.bgClass} ${meta.textClass}`
                        : "border-[#1F293D] bg-[#0A0D14] text-slate-400 hover:text-slate-200"
                    }`}
                  >
                    <SeverityIcon severity={sev} />
                    <span>{sev}</span>
                    <span className="font-mono text-[11px] opacity-80">
                      {count}
                    </span>
                  </button>
                );
              })}
            </div>

            {hasActiveFilter && (
              <button
                type="button"
                onClick={resetFilters}
                className="flex items-center gap-1 rounded-lg border border-[#1F293D] bg-[#0A0D14] px-2.5 py-1.5 text-xs text-slate-300 hover:border-slate-500 hover:text-white"
              >
                <X className="h-3.5 w-3.5" />
                Reset
              </button>
            )}
          </div>
        </div>

        {/* RuleId Quick Filter Chips (SPC001..SPC010) */}
        <div className="mt-3 flex flex-wrap items-center gap-1.5 border-t border-[#1F293D] pt-3">
          <span className="mr-1 font-mono text-[11px] uppercase tracking-wider text-slate-500">
            Rules:
          </span>
          <button
            type="button"
            onClick={() => setSelectedRule("ALL")}
            className={`rounded-md border px-2 py-1 font-mono text-[11px] transition ${
              selectedRule === "ALL"
                ? "border-cyan-500/60 bg-cyan-500/15 text-cyan-300"
                : "border-[#1F293D] bg-[#0A0D14] text-slate-400 hover:text-slate-200"
            }`}
          >
            ALL ({issues.length})
          </button>
          {RULE_CODES.map((rule) => {
            const count = ruleCounts.get(rule.code) ?? 0;
            const active = selectedRule === rule.code;
            return (
              <button
                key={rule.code}
                type="button"
                title={rule.label}
                onClick={() => setSelectedRule(active ? "ALL" : rule.code)}
                className={`rounded-md border px-2 py-1 font-mono text-[11px] transition ${
                  active
                    ? "border-cyan-400/70 bg-cyan-500/20 text-cyan-200"
                    : count > 0
                    ? "border-[#26324A] bg-[#0A0D14] text-slate-300 hover:border-slate-500"
                    : "border-[#182030] bg-[#0A0D14]/60 text-slate-600 hover:text-slate-400"
                }`}
              >
                {rule.code}
                <span className="ml-1 opacity-75">({count})</span>
              </button>
            );
          })}
        </div>
      </div>

      {/* Results Header */}
      <div className="flex items-center justify-between px-1 text-xs text-slate-400">
        <span>
          Showing{" "}
          <strong className="font-mono text-slate-200">
            {filteredIssues.length}
          </strong>{" "}
          of{" "}
          <strong className="font-mono text-slate-200">{issues.length}</strong>{" "}
          cross-stack diagnostics
        </span>
      </div>

      {/* Issues List */}
      {filteredIssues.length === 0 ? (
        <div className="rounded-xl border border-[#1F293D] bg-[#101521] p-10 text-center">
          <p className="text-sm font-medium text-slate-300">
            {issues.length === 0
              ? "Zero cross-stack diagnostics detected in this repository."
              : "No diagnostics match the active filters."}
          </p>
          {hasActiveFilter && (
            <button
              type="button"
              onClick={resetFilters}
              className="mt-3 rounded-lg border border-cyan-500/40 bg-cyan-500/15 px-3 py-1.5 text-xs font-medium text-cyan-300 hover:bg-cyan-500/25"
            >
              Clear Filters
            </button>
          )}
        </div>
      ) : (
        <div className="grid grid-cols-1 gap-3">
          {filteredIssues.map((issue, idx) => {
            const sev = normalizeSeverity(issue.severity);
            const layer = normalizeLayer(issue.layer);
            const sevMeta = SEVERITY_META[sev];
            const layerMeta = LAYER_META[layer];
            const matchingNodeId = onInspectNode
              ? findMatchingNodeId(issue)
              : null;

            return (
              <article
                key={`${issue.ruleId}-${issue.filePath}-${issue.lineNumber}-${idx}`}
                className="rounded-xl border border-[#1F293D] bg-[#101521] p-4 transition hover:border-[#2E3C57]"
              >
                {/* Card Header */}
                <div className="flex flex-wrap items-start justify-between gap-2">
                  <div className="flex flex-wrap items-center gap-2">
                    <span
                      className={`inline-flex items-center gap-1 rounded-md border px-2 py-0.5 font-mono text-[11px] font-semibold ${sevMeta.borderClass} ${sevMeta.bgClass} ${sevMeta.textClass}`}
                    >
                      <SeverityIcon severity={sev} />
                      {sev.toUpperCase()}
                    </span>
                    <span className="rounded-md border border-[#2B3750] bg-[#0A0D14] px-2 py-0.5 font-mono text-xs font-semibold text-cyan-300">
                      {issue.ruleId}
                    </span>
                    <span
                      className={`rounded-md border px-2 py-0.5 font-mono text-[11px] font-medium ${layerMeta.borderClass} ${layerMeta.bgClass} ${layerMeta.textClass}`}
                    >
                      {layerMeta.label}
                    </span>
                    {issue.relatedSymbol && (
                      <span className="inline-flex items-center gap-1 rounded-md border border-violet-500/30 bg-violet-500/10 px-2 py-0.5 font-mono text-[11px] text-violet-300">
                        <Code2 className="h-3 w-3" />
                        {issue.relatedSymbol}
                      </span>
                    )}
                  </div>

                  <div className="flex items-center gap-2">
                    <span
                      title={`${issue.filePath}:${issue.lineNumber}`}
                      className="inline-flex items-center gap-1.5 rounded-md border border-[#1F293D] bg-[#0A0D14] px-2.5 py-1 font-mono text-xs text-slate-300"
                    >
                      <FileCode className="h-3.5 w-3.5 text-slate-500" />
                      {formatShortPath(issue.filePath)}:{issue.lineNumber}
                    </span>

                    {onInspectNode && matchingNodeId && (
                      <button
                        type="button"
                        onClick={() => onInspectNode(matchingNodeId)}
                        className="inline-flex items-center gap-1 rounded-md border border-cyan-500/40 bg-cyan-500/10 px-2.5 py-1 text-xs font-medium text-cyan-300 transition hover:bg-cyan-500/20"
                      >
                        <Crosshair className="h-3.5 w-3.5" />
                        Blast Radius
                      </button>
                    )}
                  </div>
                </div>

                <h3 className="mt-2.5 text-sm font-semibold text-slate-100">
                  {issue.title}
                </h3>

                {/* Code Snippet */}
                {issue.codeSnippet && (
                  <div className="mt-3 overflow-x-auto rounded-lg border border-[#1B2436] bg-[#080B12] font-mono text-xs">
                    <div className="flex items-stretch">
                      <span className="select-none border-r border-[#1B2436] bg-[#0D121D] px-2.5 py-2 text-right text-slate-500">
                        {issue.lineNumber}
                      </span>
                      <pre className="flex-1 overflow-x-auto px-3 py-2 text-slate-200 whitespace-pre-wrap break-all">
                        {issue.codeSnippet}
                      </pre>
                    </div>
                  </div>
                )}

                {/* Root Cause & Suggested Fix */}
                <div className="mt-3 grid grid-cols-1 gap-3 md:grid-cols-2">
                  <div className="rounded-lg border border-red-500/20 bg-red-950/15 p-3">
                    <div className="flex items-center gap-1.5 text-[11px] font-semibold uppercase tracking-wider text-red-300">
                      <Sparkles className="h-3.5 w-3.5" />
                      Root Cause
                    </div>
                    <p className="mt-1 text-xs leading-relaxed text-slate-300">
                      {issue.rootCause}
                    </p>
                  </div>

                  <div className="rounded-lg border border-emerald-500/20 bg-emerald-950/15 p-3">
                    <div className="flex items-center gap-1.5 text-[11px] font-semibold uppercase tracking-wider text-emerald-300">
                      <Wrench className="h-3.5 w-3.5" />
                      Suggested Fix
                    </div>
                    <p className="mt-1 text-xs leading-relaxed text-slate-300">
                      {issue.suggestedFix}
                    </p>
                  </div>
                </div>
              </article>
            );
          })}
        </div>
      )}
    </div>
  );
}
