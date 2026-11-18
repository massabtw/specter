"use client";

import React, { useCallback, useEffect, useMemo, useRef, useState } from "react";
import {
  Crosshair,
  Maximize2,
  Pause,
  Play,
  RotateCcw,
  ZoomIn,
  ZoomOut,
} from "lucide-react";
import {
  ERROR_NODE_COLOR,
  LAYER_META,
  STACK_LAYERS,
  formatShortPath,
  normalizeLayer,
  type HypergraphEdge,
  type HypergraphNode,
  type StackLayer,
} from "@/lib/types";

interface LineageCanvasGraphProps {
  nodes: HypergraphNode[];
  edges: HypergraphEdge[];
  selectedNodeId: string | null;
  impactedNodeIds?: ReadonlySet<string>;
  onSelectNode: (node: HypergraphNode | null) => void;
}

interface SimNode {
  id: string;
  data: HypergraphNode;
  layer: StackLayer;
  x: number;
  y: number;
  vx: number;
  vy: number;
  radius: number;
  anchorX: number;
}

interface CameraState {
  offsetX: number;
  offsetY: number;
  scale: number;
}

interface LineageSets {
  upstream: Set<string>;
  downstream: Set<string>;
}

function computeLineageSets(
  startId: string | null,
  edges: HypergraphEdge[]
): LineageSets {
  const upstream = new Set<string>();
  const downstream = new Set<string>();
  if (!startId) return { upstream, downstream };

  const forward = new Map<string, string[]>();
  const reverse = new Map<string, string[]>();

  for (const edge of edges) {
    let fList = forward.get(edge.sourceId);
    if (!fList) {
      fList = [];
      forward.set(edge.sourceId, fList);
    }
    fList.push(edge.targetId);

    let rList = reverse.get(edge.targetId);
    if (!rList) {
      rList = [];
      reverse.set(edge.targetId, rList);
    }
    rList.push(edge.sourceId);
  }

  // Downstream BFS
  const qDown: string[] = [startId];
  const visitedDown = new Set<string>([startId]);
  while (qDown.length > 0) {
    const curr = qDown.shift();
    if (!curr) continue;
    const nexts = forward.get(curr) ?? [];
    for (const next of nexts) {
      if (!visitedDown.has(next)) {
        visitedDown.add(next);
        downstream.add(next);
        qDown.push(next);
      }
    }
  }

  // Upstream BFS
  const qUp: string[] = [startId];
  const visitedUp = new Set<string>([startId]);
  while (qUp.length > 0) {
    const curr = qUp.shift();
    if (!curr) continue;
    const prevs = reverse.get(curr) ?? [];
    for (const prev of prevs) {
      if (!visitedUp.has(prev)) {
        visitedUp.add(prev);
        upstream.add(prev);
        qUp.push(prev);
      }
    }
  }

  return { upstream, downstream };
}

function nodeRadius(node: HypergraphNode): number {
  const rankBoost = Math.min(8, node.fragilityPageRank * 26);
  const depBoost = Math.min(6, node.downstreamDependents * 0.9);
  return 13 + Math.max(rankBoost, depBoost);
}

function deterministicJitter(id: string): number {
  let hash = 2166136261;
  for (let i = 0; i < id.length; i++) {
    hash ^= id.charCodeAt(i);
    hash = Math.imul(hash, 16777619);
  }
  return ((hash >>> 0) % 1000) / 1000 - 0.5;
}

export default function LineageCanvasGraph({
  nodes,
  edges,
  selectedNodeId,
  impactedNodeIds,
  onSelectNode,
}: LineageCanvasGraphProps) {
  const containerRef = useRef<HTMLDivElement | null>(null);
  const canvasRef = useRef<HTMLCanvasElement | null>(null);

  const simNodesRef = useRef<SimNode[]>([]);
  const simNodeMapRef = useRef<Map<string, SimNode>>(new Map());
  const edgesRef = useRef<HypergraphEdge[]>(edges);
  const pairSetRef = useRef<Set<string>>(new Set());

  const cameraRef = useRef<CameraState>({ offsetX: 0, offsetY: 0, scale: 1 });
  const hasInitializedCameraRef = useRef(false);
  const dprRef = useRef<number>(1);
  const wakeRenderRef = useRef<() => void>(() => {});
  const sizeRef = useRef<{ width: number; height: number }>({
    width: 800,
    height: 520,
  });

  const alphaRef = useRef<number>(1);
  const physicsPausedRef = useRef<boolean>(false);
  const [physicsPaused, setPhysicsPaused] = useState(false);

  const selectedIdRef = useRef<string | null>(selectedNodeId);
  const impactedRef = useRef<ReadonlySet<string>>(impactedNodeIds ?? new Set());
  const lineageRef = useRef<LineageSets>({
    upstream: new Set(),
    downstream: new Set(),
  });
  const onSelectNodeRef = useRef(onSelectNode);

  const dragStateRef = useRef<{
    mode: "none" | "pan" | "node";
    nodeId: string | null;
    startScreenX: number;
    startScreenY: number;
    lastScreenX: number;
    lastScreenY: number;
    movedDistance: number;
  }>({
    mode: "none",
    nodeId: null,
    startScreenX: 0,
    startScreenY: 0,
    lastScreenX: 0,
    lastScreenY: 0,
    movedDistance: 0,
  });

  const hoveredIdRef = useRef<string | null>(null);
  const [hoveredNode, setHoveredNode] = useState<HypergraphNode | null>(null);
  const [zoomPercent, setZoomPercent] = useState<number>(100);

  onSelectNodeRef.current = onSelectNode;
  selectedIdRef.current = selectedNodeId;
  impactedRef.current = impactedNodeIds ?? new Set();

  const lineage = useMemo(
    () => computeLineageSets(selectedNodeId, edges),
    [selectedNodeId, edges]
  );
  lineageRef.current = lineage;

  useEffect(() => {
    wakeRenderRef.current();
  }, [selectedNodeId, impactedNodeIds, edges]);

  const fitToView = useCallback(() => {
    const list = simNodesRef.current;
    const { width, height } = sizeRef.current;
    if (list.length === 0 || width <= 0 || height <= 0) {
      cameraRef.current = { offsetX: width / 2, offsetY: height / 2, scale: 1 };
      setZoomPercent(100);
      wakeRenderRef.current();
      return;
    }

    let minX = Infinity;
    let maxX = -Infinity;
    let minY = Infinity;
    let maxY = -Infinity;
    for (const n of list) {
      minX = Math.min(minX, n.x - n.radius - 40);
      maxX = Math.max(maxX, n.x + n.radius + 40);
      minY = Math.min(minY, n.y - n.radius - 30);
      maxY = Math.max(maxY, n.y + n.radius + 36);
    }

    const spanX = Math.max(120, maxX - minX);
    const spanY = Math.max(120, maxY - minY);
    const padding = 48;
    const rawScale = Math.min(
      (width - padding * 2) / spanX,
      (height - padding * 2) / spanY
    );
    const clampedScale = Math.max(0.35, Math.min(1.45, rawScale));
    const centerX = (minX + maxX) / 2;
    const centerY = (minY + maxY) / 2;

    cameraRef.current = {
      scale: clampedScale,
      offsetX: width / 2 - centerX * clampedScale,
      offsetY: height / 2 - centerY * clampedScale,
    };
    setZoomPercent(Math.round(clampedScale * 100));
    wakeRenderRef.current();
  }, []);

  // Synchronize graph data into physics simulation
  useEffect(() => {
    edgesRef.current = edges;
    const pairSet = new Set<string>();
    for (const e of edges) {
      pairSet.add(`${e.sourceId}=>${e.targetId}`);
    }
    pairSetRef.current = pairSet;

    hoveredIdRef.current = null;
    setHoveredNode(null);

    const prevMap = simNodeMapRef.current;
    const laneGroups = new Map<StackLayer, HypergraphNode[]>();
    for (const layer of STACK_LAYERS) {
      laneGroups.set(layer, []);
    }
    for (const n of nodes) {
      const layer = normalizeLayer(n.layer);
      const list = laneGroups.get(layer);
      if (list) list.push(n);
    }

    const nextNodes: SimNode[] = [];
    const nextMap = new Map<string, SimNode>();
    let newNodeCount = 0;

    for (const layer of STACK_LAYERS) {
      const group = laneGroups.get(layer) ?? [];
      const laneOrder = LAYER_META[layer].laneOrder;
      const anchorX = (laneOrder - 2.5) * 190;

      for (let idx = 0; idx < group.length; idx++) {
        const node = group[idx];
        if (!node) continue;
        const existing = prevMap.get(node.id);
        const spreadY = (idx - (group.length - 1) / 2) * 88;
        const jitter = deterministicJitter(node.id) * 26;

        const simNode: SimNode = existing
          ? {
              ...existing,
              data: node,
              layer,
              radius: nodeRadius(node),
              anchorX,
            }
          : {
              id: node.id,
              data: node,
              layer,
              x: anchorX + jitter,
              y: spreadY + deterministicJitter(`${node.id}:y`) * 20,
              vx: 0,
              vy: 0,
              radius: nodeRadius(node),
              anchorX,
            };

        if (!existing) newNodeCount++;
        nextNodes.push(simNode);
        nextMap.set(node.id, simNode);
      }
    }

    simNodesRef.current = nextNodes;
    simNodeMapRef.current = nextMap;
    wakeRenderRef.current();

    if (newNodeCount > 0) {
      alphaRef.current = 1;
      wakeRenderRef.current();
      // Fit view smoothly once layout settles slightly
      const timer = window.setTimeout(() => {
        fitToView();
      }, 120);
      return () => window.clearTimeout(timer);
    }
    return undefined;
  }, [nodes, edges, fitToView]);

  // Resize observer for crisp HiDPI canvas
  useEffect(() => {
    const container = containerRef.current;
    if (!container) return;

    const updateSize = () => {
      const rect = container.getBoundingClientRect();
      if (rect.width <= 0 || rect.height <= 0) return;
      const width = Math.floor(rect.width);
      const height = Math.floor(rect.height);
      const prev = sizeRef.current;
      sizeRef.current = { width, height };

      if (!hasInitializedCameraRef.current) {
        hasInitializedCameraRef.current = true;
        cameraRef.current.offsetX = width / 2;
        cameraRef.current.offsetY = height / 2;
      } else {
        cameraRef.current.offsetX += (width - prev.width) / 2;
        cameraRef.current.offsetY += (height - prev.height) / 2;
      }

      const canvas = canvasRef.current;
      if (canvas) {
        const dpr = window.devicePixelRatio || 1;
        dprRef.current = dpr;
        canvas.width = Math.floor(width * dpr);
        canvas.height = Math.floor(height * dpr);
      }
      wakeRenderRef.current();
    };

    updateSize();
    const observer = new ResizeObserver(updateSize);
    observer.observe(container);
    return () => observer.disconnect();
  }, []);

  // Non-passive wheel zoom listener
  useEffect(() => {
    const canvas = canvasRef.current;
    if (!canvas) return;

    const onWheel = (e: WheelEvent) => {
      e.preventDefault();
      const rect = canvas.getBoundingClientRect();
      const sx = e.clientX - rect.left;
      const sy = e.clientY - rect.top;

      const cam = cameraRef.current;
      const zoomFactor = e.deltaY < 0 ? 1.1 : 0.9;
      const nextScale = Math.max(0.25, Math.min(3.5, cam.scale * zoomFactor));
      const wx = (sx - cam.offsetX) / cam.scale;
      const wy = (sy - cam.offsetY) / cam.scale;

      cam.scale = nextScale;
      cam.offsetX = sx - wx * nextScale;
      cam.offsetY = sy - wy * nextScale;
      setZoomPercent(Math.round(nextScale * 100));
      wakeRenderRef.current();
    };

    canvas.addEventListener("wheel", onWheel, { passive: false });
    return () => canvas.removeEventListener("wheel", onWheel);
  }, []);

  // Main physics & wake-on-demand rendering loop
  useEffect(() => {
    let rafId = 0;
    let rafScheduled = false;
    let dashTick = 0;

    const scheduleFrame = () => {
      if (rafScheduled || typeof document === "undefined" || document.hidden) {
        return;
      }
      rafScheduled = true;
      rafId = requestAnimationFrame(renderFrame);
    };

    wakeRenderRef.current = scheduleFrame;

    const stepPhysics = () => {
      const list = simNodesRef.current;
      const count = list.length;
      if (count === 0 || physicsPausedRef.current || alphaRef.current <= 0) return;

      const alpha = alphaRef.current;
      const draggedId =
        dragStateRef.current.mode === "node" ? dragStateRef.current.nodeId : null;

      // Coulomb repulsion (O(N^2), fast for compiler/repo hypergraphs)
      const coulombK = 7400;
      for (let i = 0; i < count; i++) {
        const a = list[i];
        if (!a) continue;
        for (let j = i + 1; j < count; j++) {
          const b = list[j];
          if (!b) continue;
          let dx = b.x - a.x;
          let dy = b.y - a.y;
          if (dx === 0 && dy === 0) {
            dx = 0.5;
            dy = 0.5;
          }
          const distSq = dx * dx + dy * dy + 36;
          const dist = Math.sqrt(distSq);
          const force = Math.min(45, (coulombK / distSq) * alpha);
          const fx = (dx / dist) * force;
          const fy = (dy / dist) * force;

          if (a.id !== draggedId) {
            a.vx -= fx;
            a.vy -= fy;
          }
          if (b.id !== draggedId) {
            b.vx += fx;
            b.vy += fy;
          }
        }
      }

      // Hooke's law springs along directed hypergraph edges
      const nodeMap = simNodeMapRef.current;
      const restLength = 140;
      const springK = 0.048;
      for (const edge of edgesRef.current) {
        if (edge.sourceId === edge.targetId) continue;
        const src = nodeMap.get(edge.sourceId);
        const tgt = nodeMap.get(edge.targetId);
        if (!src || !tgt) continue;

        const dx = tgt.x - src.x;
        const dy = tgt.y - src.y;
        const dist = Math.sqrt(dx * dx + dy * dy) || 1;
        const displacement = dist - restLength;
        const force = springK * displacement * alpha;
        const fx = (dx / dist) * force;
        const fy = (dy / dist) * force;

        if (src.id !== draggedId) {
          src.vx += fx;
          src.vy += fy;
        }
        if (tgt.id !== draggedId) {
          tgt.vx -= fx;
          tgt.vy -= fy;
        }
      }

      // Gentle layer-lane anchor & vertical centering
      for (let i = 0; i < count; i++) {
        const n = list[i];
        if (!n || n.id === draggedId) continue;
        n.vx += (n.anchorX - n.x) * 0.0085 * alpha;
        n.vy += (0 - n.y) * 0.007 * alpha;

        n.vx *= 0.82;
        n.vy *= 0.82;

        const speed = Math.sqrt(n.vx * n.vx + n.vy * n.vy);
        if (speed > 20) {
          n.vx = (n.vx / speed) * 20;
          n.vy = (n.vy / speed) * 20;
        }

        n.x += n.vx;
        n.y += n.vy;
      }

      alphaRef.current = alpha < 0.005 ? 0 : alpha * 0.992;
    };

    const drawArrowhead = (
      ctx: CanvasRenderingContext2D,
      tipX: number,
      tipY: number,
      angle: number,
      size: number
    ) => {
      ctx.beginPath();
      ctx.moveTo(tipX, tipY);
      ctx.lineTo(
        tipX - size * Math.cos(angle - Math.PI / 6),
        tipY - size * Math.sin(angle - Math.PI / 6)
      );
      ctx.lineTo(
        tipX - size * Math.cos(angle + Math.PI / 6),
        tipY - size * Math.sin(angle + Math.PI / 6)
      );
      ctx.closePath();
      ctx.fill();
    };

    const renderFrame = (timeMs: number) => {
      rafScheduled = false;
      stepPhysics();
      dashTick = (dashTick + 0.65) % 24;

      const canvas = canvasRef.current;
      if (!canvas) {
        return;
      }
      const ctx = canvas.getContext("2d");
      if (!ctx) {
        return;
      }

      const { width, height } = sizeRef.current;
      const dpr = window.devicePixelRatio || 1;
      const expectedW = Math.floor(width * dpr);
      const expectedH = Math.floor(height * dpr);
      if (dpr !== dprRef.current || canvas.width !== expectedW || canvas.height !== expectedH) {
        dprRef.current = dpr;
        canvas.width = expectedW;
        canvas.height = expectedH;
      }
      ctx.save();
      ctx.scale(dpr, dpr);

      // Clear background
      ctx.fillStyle = "#080B12";
      ctx.fillRect(0, 0, width, height);

      const cam = cameraRef.current;

      // Subtle tactical dot grid in world space
      const gridSpacing = 44 * cam.scale;
      if (gridSpacing >= 14) {
        ctx.fillStyle = "rgba(148, 163, 184, 0.08)";
        const startX = ((cam.offsetX % gridSpacing) + gridSpacing) % gridSpacing;
        const startY = ((cam.offsetY % gridSpacing) + gridSpacing) % gridSpacing;
        for (let gx = startX; gx < width; gx += gridSpacing) {
          for (let gy = startY; gy < height; gy += gridSpacing) {
            ctx.fillRect(gx, gy, 1.2, 1.2);
          }
        }
      }

      ctx.translate(cam.offsetX, cam.offsetY);
      ctx.scale(cam.scale, cam.scale);

      const selectedId = selectedIdRef.current;
      const hoveredId = hoveredIdRef.current;
      const { upstream, downstream } = lineageRef.current;
      const impacted = impactedRef.current;
      const hasFocus = selectedId !== null;
      const nodeMap = simNodeMapRef.current;
      const pairSet = pairSetRef.current;

      // Draw edges
      for (const edge of edgesRef.current) {
        const src = nodeMap.get(edge.sourceId);
        const tgt = nodeMap.get(edge.targetId);
        if (!src || !tgt) continue;

        const isUpEdge =
          hasFocus &&
          (src.id === selectedId || upstream.has(src.id)) &&
          (tgt.id === selectedId || upstream.has(tgt.id)) &&
          (upstream.has(src.id) || tgt.id === selectedId) &&
          !(downstream.has(src.id) && tgt.id !== selectedId);

        const isDownEdge =
          hasFocus &&
          (src.id === selectedId || downstream.has(src.id) || impacted.has(src.id)) &&
          (downstream.has(tgt.id) || impacted.has(tgt.id));

        const isHighlighted = isUpEdge || isDownEdge;
        const isHoveredEdge =
          hoveredId !== null && (src.id === hoveredId || tgt.id === hoveredId);

        ctx.save();
        if (hasFocus && !isHighlighted && !isHoveredEdge) {
          ctx.globalAlpha = 0.12;
        } else if (isHighlighted) {
          ctx.globalAlpha = 0.95;
        } else {
          ctx.globalAlpha = 0.55;
        }

        const edgeColor = isDownEdge
          ? "#F97316"
          : isUpEdge
          ? "#38BDF8"
          : isHoveredEdge
          ? "#94A3B8"
          : "#334155";

        ctx.strokeStyle = edgeColor;
        ctx.fillStyle = edgeColor;
        ctx.lineWidth = isHighlighted ? 2.2 : isHoveredEdge ? 1.8 : 1.25;

        if (isDownEdge) {
          ctx.setLineDash([7, 5]);
          ctx.lineDashOffset = -dashTick;
        } else if (isUpEdge) {
          ctx.setLineDash([5, 4]);
          ctx.lineDashOffset = dashTick;
        }

        if (src.id === tgt.id) {
          // Self-loop cycle indicator
          const loopR = src.radius + 10;
          ctx.beginPath();
          ctx.arc(src.x, src.y - src.radius - 6, loopR * 0.65, 0, Math.PI * 2);
          ctx.stroke();
          ctx.restore();
          continue;
        }

        const dx = tgt.x - src.x;
        const dy = tgt.y - src.y;
        const dist = Math.sqrt(dx * dx + dy * dy) || 1;
        const ux = dx / dist;
        const uy = dy / dist;

        const hasReverse = pairSet.has(`${edge.targetId}=>${edge.sourceId}`);
        const curveOffset = hasReverse ? 24 : 0;
        const nx = -uy;
        const ny = ux;
        const ctrlX = (src.x + tgt.x) / 2 + nx * curveOffset;
        const ctrlY = (src.y + tgt.y) / 2 + ny * curveOffset;

        const startX = src.x + ux * (src.radius + 2);
        const startY = src.y + uy * (src.radius + 2);

        let endX = tgt.x - ux * (tgt.radius + 5);
        let endY = tgt.y - uy * (tgt.radius + 5);
        let endAngle = Math.atan2(dy, dx);

        if (hasReverse) {
          const tx = tgt.x - ctrlX;
          const ty = tgt.y - ctrlY;
          const tLen = Math.sqrt(tx * tx + ty * ty) || 1;
          endX = tgt.x - (tx / tLen) * (tgt.radius + 5);
          endY = tgt.y - (ty / tLen) * (tgt.radius + 5);
          endAngle = Math.atan2(ty, tx);
        }

        ctx.beginPath();
        ctx.moveTo(startX, startY);
        if (hasReverse) {
          ctx.quadraticCurveTo(ctrlX, ctrlY, endX, endY);
        } else {
          ctx.lineTo(endX, endY);
        }
        ctx.stroke();

        ctx.setLineDash([]);
        drawArrowhead(ctx, endX, endY, endAngle, isHighlighted ? 8 : 6.5);

        // Relation type pill on highlighted edges
        if (isHighlighted && cam.scale >= 0.55) {
          const labelX = hasReverse ? ctrlX : (startX + endX) / 2;
          const labelY = hasReverse ? ctrlY : (startY + endY) / 2;
          ctx.font = "500 9px ui-monospace, SFMono-Regular, monospace";
          const tw = ctx.measureText(edge.relationType).width;
          ctx.fillStyle = "rgba(10, 13, 20, 0.88)";
          ctx.fillRect(labelX - tw / 2 - 4, labelY - 7, tw + 8, 13);
          ctx.fillStyle = isDownEdge ? "#FDBA74" : "#7DD3FC";
          ctx.textAlign = "center";
          ctx.textBaseline = "middle";
          ctx.fillText(edge.relationType, labelX, labelY);
        }

        ctx.restore();
      }

      // Draw nodes
      const pulse = 0.5 + 0.5 * Math.sin(timeMs * 0.005);
      for (const n of simNodesRef.current) {
        const isSelected = n.id === selectedId;
        const isHovered = n.id === hoveredId;
        const isUp = upstream.has(n.id);
        const isDown = downstream.has(n.id) || impacted.has(n.id);
        const inActiveLineage = isSelected || isUp || isDown;

        ctx.save();
        if (hasFocus && !inActiveLineage && !isHovered) {
          ctx.globalAlpha = 0.2;
        }

        const layerColor = LAYER_META[n.layer].color;
        const fillColor = n.data.hasError ? ERROR_NODE_COLOR : layerColor;

        // Error pulse halo
        if (n.data.hasError) {
          ctx.beginPath();
          ctx.arc(n.x, n.y, n.radius + 5 + pulse * 4, 0, Math.PI * 2);
          ctx.strokeStyle = `rgba(239, 68, 68, ${0.35 + pulse * 0.35})`;
          ctx.lineWidth = 2;
          ctx.stroke();
        }

        // Selection or Lineage ring
        if (isSelected) {
          ctx.beginPath();
          ctx.arc(n.x, n.y, n.radius + 7, 0, Math.PI * 2);
          ctx.strokeStyle = "#FFFFFF";
          ctx.lineWidth = 2.5;
          ctx.stroke();
        } else if (isDown) {
          ctx.beginPath();
          ctx.arc(n.x, n.y, n.radius + 5, 0, Math.PI * 2);
          ctx.strokeStyle = "#F97316";
          ctx.lineWidth = 2;
          ctx.stroke();
        } else if (isUp) {
          ctx.beginPath();
          ctx.arc(n.x, n.y, n.radius + 5, 0, Math.PI * 2);
          ctx.strokeStyle = "#38BDF8";
          ctx.lineWidth = 2;
          ctx.stroke();
        } else if (isHovered) {
          ctx.beginPath();
          ctx.arc(n.x, n.y, n.radius + 4, 0, Math.PI * 2);
          ctx.strokeStyle = "rgba(255, 255, 255, 0.7)";
          ctx.lineWidth = 1.8;
          ctx.stroke();
        }

        // Main node circle
        ctx.beginPath();
        ctx.arc(n.x, n.y, n.radius, 0, Math.PI * 2);
        ctx.fillStyle = fillColor;
        ctx.fill();

        // Crisp inner stroke preserving layer identity even on error nodes
        ctx.lineWidth = n.data.hasError ? 2.5 : 1.5;
        ctx.strokeStyle = n.data.hasError ? layerColor : "#0A0D14";
        ctx.stroke();

        // Short layer tag inside circle
        ctx.fillStyle = "#080B12";
        ctx.font = "700 8.5px ui-monospace, SFMono-Regular, monospace";
        ctx.textAlign = "center";
        ctx.textBaseline = "middle";
        const badgeText =
          n.layer === "AspNetEndpoint"
            ? "API"
            : n.layer === "Architecture"
            ? "ARC"
            : n.layer === "TypeScript"
            ? "TS"
            : n.layer === "CSharp"
            ? "C#"
            : n.layer === "Dapper"
            ? "DAP"
            : "SQL";
        ctx.fillText(badgeText, n.x, n.y + 0.5);

        // Node label pill below node
        if (cam.scale >= 0.45 || inActiveLineage || isHovered) {
          const shortLabel =
            n.data.label.length > 26
              ? `${n.data.label.slice(0, 24)}…`
              : n.data.label;
          ctx.font =
            "600 10.5px ui-monospace, SFMono-Regular, Menlo, monospace";
          const tw = ctx.measureText(shortLabel).width;
          const pillW = tw + 12;
          const pillH = 16;
          const pillX = n.x - pillW / 2;
          const pillY = n.y + n.radius + 6;

          ctx.fillStyle = isSelected
            ? "rgba(30, 41, 59, 0.96)"
            : "rgba(10, 13, 20, 0.84)";
          ctx.strokeStyle = isSelected
            ? "rgba(255, 255, 255, 0.5)"
            : n.data.hasError
            ? "rgba(239, 68, 68, 0.5)"
            : "rgba(51, 65, 85, 0.65)";
          ctx.lineWidth = 1;
          ctx.beginPath();
          ctx.roundRect(pillX, pillY, pillW, pillH, 4);
          ctx.fill();
          ctx.stroke();

          ctx.fillStyle = isSelected
            ? "#F8FAFC"
            : n.data.hasError
            ? "#FCA5A5"
            : "#CBD5E1";
          ctx.textAlign = "center";
          ctx.textBaseline = "middle";
          ctx.fillText(shortLabel, n.x, pillY + pillH / 2 + 0.5);
        }

        ctx.restore();
      }

      ctx.restore();

      const hasActiveAnimation =
        simNodesRef.current.length > 0 &&
        ((alphaRef.current > 0 && !physicsPausedRef.current) ||
          dragStateRef.current.mode !== "none" ||
          selectedIdRef.current !== null ||
          simNodesRef.current.some((n) => n.data.hasError));

      if (hasActiveAnimation) {
        scheduleFrame();
      }
    };

    const onVisibilityChange = () => {
      if (!document.hidden) {
        scheduleFrame();
      }
    };

    document.addEventListener("visibilitychange", onVisibilityChange);
    scheduleFrame();
    return () => {
      document.removeEventListener("visibilitychange", onVisibilityChange);
      wakeRenderRef.current = () => {};
      if (rafId) {
        cancelAnimationFrame(rafId);
      }
    };
  }, []);

  const hitTestNode = (screenX: number, screenY: number): SimNode | null => {
    const cam = cameraRef.current;
    const wx = (screenX - cam.offsetX) / cam.scale;
    const wy = (screenY - cam.offsetY) / cam.scale;
    const list = simNodesRef.current;
    for (let i = list.length - 1; i >= 0; i--) {
      const n = list[i];
      if (!n) continue;
      const dx = wx - n.x;
      const dy = wy - n.y;
      const hitRadius = n.radius + 5;
      if (dx * dx + dy * dy <= hitRadius * hitRadius) {
        return n;
      }
    }
    return null;
  };

  const getPointerCoords = (e: React.PointerEvent<HTMLCanvasElement>) => {
    const rect = e.currentTarget.getBoundingClientRect();
    return {
      x: e.clientX - rect.left,
      y: e.clientY - rect.top,
    };
  };

  const handlePointerDown = (e: React.PointerEvent<HTMLCanvasElement>) => {
    e.currentTarget.setPointerCapture(e.pointerId);
    const { x, y } = getPointerCoords(e);
    const hit = hitTestNode(x, y);

    if (hit) {
      dragStateRef.current = {
        mode: "node",
        nodeId: hit.id,
        startScreenX: x,
        startScreenY: y,
        lastScreenX: x,
        lastScreenY: y,
        movedDistance: 0,
      };
      hit.vx = 0;
      hit.vy = 0;
    } else {
      dragStateRef.current = {
        mode: "pan",
        nodeId: null,
        startScreenX: x,
        startScreenY: y,
        lastScreenX: x,
        lastScreenY: y,
        movedDistance: 0,
      };
    }
  };

  const handlePointerMove = (e: React.PointerEvent<HTMLCanvasElement>) => {
    const { x, y } = getPointerCoords(e);
    const drag = dragStateRef.current;

    if (drag.mode === "node" && drag.nodeId) {
      const node = simNodeMapRef.current.get(drag.nodeId);
      if (node) {
        const cam = cameraRef.current;
        node.x = (x - cam.offsetX) / cam.scale;
        node.y = (y - cam.offsetY) / cam.scale;
        node.vx = 0;
        node.vy = 0;
        alphaRef.current = Math.max(alphaRef.current, 0.45);
      }
      drag.movedDistance += Math.hypot(x - drag.lastScreenX, y - drag.lastScreenY);
      drag.lastScreenX = x;
      drag.lastScreenY = y;
      wakeRenderRef.current();
      return;
    }

    if (drag.mode === "pan") {
      const dx = x - drag.lastScreenX;
      const dy = y - drag.lastScreenY;
      cameraRef.current.offsetX += dx;
      cameraRef.current.offsetY += dy;
      drag.movedDistance += Math.hypot(dx, dy);
      drag.lastScreenX = x;
      drag.lastScreenY = y;
      wakeRenderRef.current();
      return;
    }

    const hit = hitTestNode(x, y);
    const nextHoverId = hit ? hit.id : null;
    if (nextHoverId !== hoveredIdRef.current) {
      hoveredIdRef.current = nextHoverId;
      setHoveredNode(hit ? hit.data : null);
      wakeRenderRef.current();
    }
  };

  const handlePointerUp = (e: React.PointerEvent<HTMLCanvasElement>) => {
    if (e.currentTarget.hasPointerCapture(e.pointerId)) {
      e.currentTarget.releasePointerCapture(e.pointerId);
    }
    const drag = dragStateRef.current;
    if (drag.mode === "node" && drag.nodeId && drag.movedDistance < 5) {
      const clicked = simNodeMapRef.current.get(drag.nodeId);
      if (clicked) {
        onSelectNodeRef.current(clicked.data);
      }
    } else if (drag.mode === "pan" && drag.movedDistance < 5) {
      onSelectNodeRef.current(null);
    }

    dragStateRef.current.mode = "none";
    dragStateRef.current.nodeId = null;
    wakeRenderRef.current();
  };

  const handlePointerCancel = (e: React.PointerEvent<HTMLCanvasElement>) => {
    if (e.currentTarget.hasPointerCapture(e.pointerId)) {
      e.currentTarget.releasePointerCapture(e.pointerId);
    }
    dragStateRef.current.mode = "none";
    dragStateRef.current.nodeId = null;
    wakeRenderRef.current();
  };

  const handlePointerLeave = () => {
    if (hoveredIdRef.current !== null) {
      hoveredIdRef.current = null;
      setHoveredNode(null);
      wakeRenderRef.current();
    }
  };

  const zoomBy = (factor: number) => {
    const cam = cameraRef.current;
    const { width, height } = sizeRef.current;
    const cx = width / 2;
    const cy = height / 2;
    const wx = (cx - cam.offsetX) / cam.scale;
    const wy = (cy - cam.offsetY) / cam.scale;
    const nextScale = Math.max(0.25, Math.min(3.5, cam.scale * factor));
    cam.scale = nextScale;
    cam.offsetX = cx - wx * nextScale;
    cam.offsetY = cy - wy * nextScale;
    setZoomPercent(Math.round(nextScale * 100));
    wakeRenderRef.current();
  };

  const reheatLayout = () => {
    alphaRef.current = 1;
    physicsPausedRef.current = false;
    setPhysicsPaused(false);
    wakeRenderRef.current();
  };

  const togglePhysics = () => {
    const next = !physicsPausedRef.current;
    physicsPausedRef.current = next;
    setPhysicsPaused(next);
    if (!next && alphaRef.current < 0.1) {
      alphaRef.current = 0.35;
    }
    wakeRenderRef.current();
  };

  const selectedSimNode = useMemo(
    () =>
      selectedNodeId
        ? nodes.find((n) => n.id === selectedNodeId) ?? null
        : null,
    [nodes, selectedNodeId]
  );

  return (
    <div className="relative flex h-full min-h-[460px] w-full flex-col overflow-hidden rounded-xl border border-[#1F293D] bg-[#080B12]">
      {/* Top Overlay Header */}
      <div className="pointer-events-none absolute inset-x-3 top-3 z-10 flex flex-wrap items-start justify-between gap-2">
        <div className="pointer-events-auto flex flex-wrap items-center gap-2 rounded-lg border border-[#1F293D] bg-[#0A0D14]/90 px-3 py-1.5 backdrop-blur-md">
          <span className="flex items-center gap-1.5 text-xs font-semibold uppercase tracking-wider text-slate-200">
            <Crosshair className="h-3.5 w-3.5 text-cyan-400" />
            Cross-Stack Lineage Hypergraph
          </span>
          <span className="text-xs text-slate-500">·</span>
          <span className="font-mono text-xs text-slate-400">
            {nodes.length} nodes / {edges.length} edges
          </span>
          {selectedSimNode && (
            <>
              <span className="text-xs text-slate-500">·</span>
              <span className="rounded bg-sky-500/15 px-1.5 py-0.5 font-mono text-[11px] text-sky-300">
                Upstream {lineage.upstream.size}
              </span>
              <span className="rounded bg-orange-500/15 px-1.5 py-0.5 font-mono text-[11px] text-orange-300">
                Downstream {lineage.downstream.size}
              </span>
            </>
          )}
        </div>

        {/* Canvas Camera & Physics Controls */}
        <div className="pointer-events-auto flex items-center gap-1 rounded-lg border border-[#1F293D] bg-[#0A0D14]/90 p-1 backdrop-blur-md">
          <button
            type="button"
            onClick={() => zoomBy(1.18)}
            title="Zoom in"
            className="rounded p-1.5 text-slate-300 transition hover:bg-slate-800 hover:text-white"
          >
            <ZoomIn className="h-3.5 w-3.5" />
          </button>
          <span className="min-w-[42px] text-center font-mono text-[11px] text-slate-400">
            {zoomPercent}%
          </span>
          <button
            type="button"
            onClick={() => zoomBy(0.85)}
            title="Zoom out"
            className="rounded p-1.5 text-slate-300 transition hover:bg-slate-800 hover:text-white"
          >
            <ZoomOut className="h-3.5 w-3.5" />
          </button>
          <div className="mx-0.5 h-4 w-px bg-[#1F293D]" />
          <button
            type="button"
            onClick={fitToView}
            title="Fit graph to view"
            className="rounded p-1.5 text-slate-300 transition hover:bg-slate-800 hover:text-white"
          >
            <Maximize2 className="h-3.5 w-3.5" />
          </button>
          <button
            type="button"
            onClick={reheatLayout}
            title="Re-run force simulation"
            className="rounded p-1.5 text-slate-300 transition hover:bg-slate-800 hover:text-white"
          >
            <RotateCcw className="h-3.5 w-3.5" />
          </button>
          <button
            type="button"
            onClick={togglePhysics}
            title={physicsPaused ? "Resume physics" : "Pause physics"}
            className="rounded p-1.5 text-slate-300 transition hover:bg-slate-800 hover:text-white"
          >
            {physicsPaused ? (
              <Play className="h-3.5 w-3.5 text-emerald-400" />
            ) : (
              <Pause className="h-3.5 w-3.5 text-cyan-400" />
            )}
          </button>
        </div>
      </div>

      {/* Canvas Container */}
      <div ref={containerRef} className="relative flex-1 w-full">
        <canvas
          ref={canvasRef}
          onPointerDown={handlePointerDown}
          onPointerMove={handlePointerMove}
          onPointerUp={handlePointerUp}
          onPointerCancel={handlePointerCancel}
          onPointerLeave={handlePointerLeave}
          className={`block h-full w-full touch-none ${
            hoveredNode ? "cursor-pointer" : "cursor-grab active:cursor-grabbing"
          }`}
        />

        {nodes.length === 0 && (
          <div className="pointer-events-none absolute inset-0 flex items-center justify-center">
            <div className="rounded-xl border border-[#1F293D] bg-[#101521]/90 px-5 py-4 text-center">
              <p className="text-sm font-medium text-slate-200">
                No hypergraph nodes loaded
              </p>
              <p className="mt-1 text-xs text-slate-400">
                Run a repository scan to visualize SQL, Dapper, C#, Endpoint & TypeScript lineage.
              </p>
            </div>
          </div>
        )}

        {/* Hover Tooltip HUD */}
        {hoveredNode && (
          <div className="pointer-events-none absolute bottom-14 left-3 z-20 max-w-sm rounded-lg border border-[#26324A] bg-[#0D1320]/95 p-3 shadow-2xl backdrop-blur-md">
            <div className="flex items-center gap-2">
              <span
                className="inline-block h-2.5 w-2.5 rounded-full"
                style={{
                  backgroundColor: hoveredNode.hasError
                    ? ERROR_NODE_COLOR
                    : LAYER_META[normalizeLayer(hoveredNode.layer)].color,
                }}
              />
              <span className="font-mono text-xs font-semibold text-white">
                {hoveredNode.label}
              </span>
              <span className="ml-auto rounded bg-slate-800 px-1.5 py-0.5 font-mono text-[10px] text-slate-300">
                {LAYER_META[normalizeLayer(hoveredNode.layer)].shortLabel}
              </span>
            </div>
            <div className="mt-1.5 font-mono text-[11px] text-slate-400">
              {formatShortPath(hoveredNode.filePath)}:{hoveredNode.lineNumber}
            </div>
            <div className="mt-2 flex items-center gap-3 text-[11px] text-slate-300">
              <span>
                PageRank:{" "}
                <strong className="font-mono text-cyan-300">
                  {hoveredNode.fragilityPageRank.toFixed(4)}
                </strong>
              </span>
              <span>
                Dependents:{" "}
                <strong className="font-mono text-amber-300">
                  {hoveredNode.downstreamDependents}
                </strong>
              </span>
              {hoveredNode.hasError && (
                <span className="rounded bg-red-500/20 px-1.5 py-0.5 font-mono text-[10px] text-red-300">
                  HAS DIAGNOSTIC
                </span>
              )}
            </div>
            <p className="mt-1.5 text-[10px] text-slate-500">
              Click to trace lineage & simulate blast radius · Drag to reposition
            </p>
          </div>
        )}
      </div>

      {/* Bottom Legend Bar */}
      <div className="flex flex-wrap items-center justify-between gap-2 border-t border-[#1F293D] bg-[#0A0D14] px-3 py-2 text-[11px] text-slate-400">
        <div className="flex flex-wrap items-center gap-3">
          <span className="flex items-center gap-1.5">
            <span className="h-2.5 w-2.5 rounded-full bg-[#10B981]" />
            SQL
          </span>
          <span className="flex items-center gap-1.5">
            <span className="h-2.5 w-2.5 rounded-full bg-[#3B82F6]" />
            Dapper / C#
          </span>
          <span className="flex items-center gap-1.5">
            <span className="h-2.5 w-2.5 rounded-full bg-[#8B5CF6]" />
            Endpoint
          </span>
          <span className="flex items-center gap-1.5">
            <span className="h-2.5 w-2.5 rounded-full bg-[#F59E0B]" />
            TypeScript
          </span>
          <span className="flex items-center gap-1.5">
            <span className="h-2.5 w-2.5 rounded-full bg-[#06B6D4]" />
            Architecture
          </span>
          <span className="flex items-center gap-1.5">
            <span className="h-2.5 w-2.5 rounded-full bg-[#EF4444]" />
            Has Error
          </span>
        </div>
        <div className="flex items-center gap-3 font-mono text-[10px] text-slate-500">
          <span className="text-sky-400">--- Upstream</span>
          <span className="text-orange-400">--- Downstream</span>
          <span>Scroll: Zoom · Drag: Pan / Pin</span>
        </div>
      </div>
    </div>
  );
}
