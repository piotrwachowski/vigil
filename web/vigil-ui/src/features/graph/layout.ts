import ELK from 'elkjs/lib/elk.bundled.js';
import type { ExecutionGraph, ProjectedHumanTask } from '@/api/generated';

/** One box of the execution graph: an agent, or the analyst when the investigation waits on a person. */
export type AgentBox = {
  id: string;
  kind: 'manager' | 'specialist' | 'subagent' | 'analyst';
  agent: string;
  state: string;
  task: string | null;
  modelCalls: number;
  toolCalls: number;
  waiting: ProjectedHumanTask[];
};

export type Placed<T> = T & { x: number; y: number; width: number; height: number };

export type Link = { id: string; from: string; to: string; state: string; human: boolean };

export const analystId = 'analyst';

const sizes: Record<AgentBox['kind'], { width: number; height: number }> = {
  manager: { width: 212, height: 64 },
  specialist: { width: 196, height: 60 },
  subagent: { width: 180, height: 48 },
  analyst: { width: 212, height: 64 },
};

/** The boxes and links to draw: the agents as the projection has them, plus the analyst while tasks wait. */
export function toBoxes(graph: ExecutionGraph, pending: ProjectedHumanTask[]): { boxes: AgentBox[]; links: Link[] } {
  const boxes: AgentBox[] = graph.nodes.map((n) => ({
    id: n.id,
    kind: n.kind === 'manager' || n.kind === 'specialist' ? n.kind : 'subagent',
    agent: n.agent,
    state: n.state,
    task: n.task,
    modelCalls: n.modelCalls,
    toolCalls: n.toolCalls,
    waiting: [],
  }));
  const links: Link[] = graph.edges.map((e) => ({ id: `edge:${e.id}`, from: e.from, to: e.to, state: e.state, human: false }));

  const manager = graph.nodes.find((n) => n.kind === 'manager');
  if (pending.length > 0 && manager) {
    boxes.push({ id: analystId, kind: 'analyst', agent: 'analyst', state: 'waiting', task: null, modelCalls: 0, toolCalls: 0, waiting: pending });
    links.push({ id: 'edge:analyst', from: manager.id, to: analystId, state: 'requested', human: true });
  }

  return { boxes, links };
}

const elk = new ELK();

/** Lays the boxes out left to right: manager, then specialists, then their sub-agents (ELK layered). */
export async function layout(boxes: AgentBox[], links: Link[]): Promise<Placed<AgentBox>[]> {
  const known = new Set(boxes.map((b) => b.id));
  const result = await elk.layout({
    id: 'root',
    layoutOptions: {
      'elk.algorithm': 'layered',
      'elk.direction': 'RIGHT',
      'elk.layered.spacing.nodeNodeBetweenLayers': '72',
      'elk.spacing.nodeNode': '20',
      'elk.layered.nodePlacement.strategy': 'NETWORK_SIMPLEX',
      'elk.layered.considerModelOrder.strategy': 'NODES_AND_EDGES',
    },
    children: boxes.map((b) => ({ id: b.id, ...sizes[b.kind] })),
    edges: links.filter((l) => known.has(l.from) && known.has(l.to)).map((l) => ({ id: l.id, sources: [l.from], targets: [l.to] })),
  });

  const positions = new Map((result.children ?? []).map((c) => [c.id, c]));
  return boxes.map((b) => {
    const placed = positions.get(b.id);
    return { ...b, x: placed?.x ?? 0, y: placed?.y ?? 0, ...sizes[b.kind] };
  });
}
