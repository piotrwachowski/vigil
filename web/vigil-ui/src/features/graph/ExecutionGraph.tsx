import { Handle, type Edge, type Node, type NodeProps, Position, ReactFlow } from '@xyflow/react';
import { useEffect, useMemo, useState } from 'react';
import type { ExecutionGraph as Graph, ProjectedHumanTask } from '@/api/generated';
import { AgentStateMark } from '@/components/status/Status';
import { agentName, count } from '@/lib/format';
import { cn } from '@/lib/utils';
import { type AgentBox, layout, type Placed, toBoxes } from './layout';

type AgentNode = Node<AgentBox, 'agent'>;

/**
 * The structure view: who delegated to whom, as boxes and lines, with the analyst as a node while the investigation
 * waits on a person. Secondary to the agent tree. Laid out with ELK (layered, left to right); re-laid out
 * only when the shape changes.
 */
export function ExecutionGraph({ graph, pending, className }: { graph: Graph; pending: ProjectedHumanTask[]; className?: string }) {
  const { boxes, links } = useMemo(() => toBoxes(graph, pending), [graph, pending]);
  const shape = boxes.map((b) => b.id).join('|') + '#' + links.map((l) => l.id).join('|');
  const [placed, setPlaced] = useState<{ shape: string; boxes: Placed<AgentBox>[] } | null>(null);

  useEffect(() => {
    let current = true;
    void layout(boxes, links).then((result) => {
      if (current) setPlaced({ shape, boxes: result });
    });
    return () => {
      current = false;
    };
    // Layout depends on the shape only; states and counters are merged in below without moving anything.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [shape]);

  const nodes: AgentNode[] = useMemo(() => {
    const positions = new Map((placed?.boxes ?? []).map((b) => [b.id, b]));
    return boxes
      .filter((b) => positions.has(b.id))
      .map((b) => {
        const at = positions.get(b.id)!;
        return { id: b.id, type: 'agent', position: { x: at.x, y: at.y }, data: b, width: at.width, height: at.height, draggable: false, connectable: false };
      });
  }, [boxes, placed]);

  const edges: Edge[] = useMemo(
    () =>
      links.map((l) => ({
        id: l.id,
        source: l.from,
        target: l.to,
        type: 'smoothstep',
        animated: false,
        className: cn('vigil-edge', l.human ? 'vigil-edge-human' : l.state !== 'completed' && 'vigil-edge-live'),
        focusable: false,
      })),
    [links],
  );

  return (
    <div className={cn('relative h-full min-h-64 w-full', className)} aria-label="Execution graph" role="group">
      <ReactFlow
        nodes={nodes}
        edges={edges}
        nodeTypes={nodeTypes}
        fitView
        fitViewOptions={{ padding: 0.12, maxZoom: 1 }}
        minZoom={0.3}
        maxZoom={1.5}
        nodesConnectable={false}
        nodesDraggable={false}
        proOptions={{ hideAttribution: true }}
        key={placed?.shape ?? 'pending'}
      />
    </div>
  );
}

function AgentCard({ data }: NodeProps<AgentNode>) {
  if (data.kind === 'analyst') {
    return <AnalystCard waiting={data.waiting} />;
  }

  const state = data.state === 'completed' ? 'done' : data.state === 'running' ? 'working' : 'requested';
  return (
    <div
      aria-label={`${agentName(data.agent)}, ${data.kind}, ${state}`}
      className={cn(
        'flex h-full flex-col justify-center gap-0.5 rounded-lg border bg-card px-3 text-card-foreground',
        data.state === 'requested' && 'border-dashed',
      )}
    >
      <Handle type="target" position={Position.Left} className="vigil-handle" />
      <div className="flex items-center gap-2">
        <AgentStateMark state={data.state} className="size-3.5" />
        <span className={cn('truncate font-medium', data.kind === 'subagent' ? 'text-xs' : 'text-sm')}>{agentName(data.agent)}</span>
      </div>
      {data.kind !== 'subagent' && (
        <span className="truncate pl-5.5 text-xs text-muted-foreground tabular-nums">
          {data.state === 'requested' ? 'Task handed over' : `${count(data.modelCalls, 'model call')}, ${count(data.toolCalls, 'tool call')}`}
        </span>
      )}
      <Handle type="source" position={Position.Right} className="vigil-handle" />
    </div>
  );
}

function AnalystCard({ waiting }: { waiting: ProjectedHumanTask[] }) {
  const approvals = waiting.filter((t) => t.kind === 'approval').length;
  const questions = waiting.filter((t) => t.kind === 'information').length;
  const reviews = waiting.filter((t) => t.kind === 'review').length;
  const parts = [
    approvals > 0 && count(approvals, 'approval'),
    questions > 0 && count(questions, 'question'),
    reviews > 0 && 'the report to review',
  ].filter(Boolean);
  return (
    <div
      aria-label={`Waiting for you: ${parts.join(', ')}`}
      className="flex h-full flex-col justify-center gap-0.5 rounded-lg border border-dashed border-attention-mark bg-attention-tint px-3"
    >
      <Handle type="target" position={Position.Left} className="vigil-handle" />
      <div className="flex items-center gap-2">
        <AgentStateMark state="waiting" className="size-3.5" />
        <span className="text-sm font-medium text-attention">Waiting for you</span>
      </div>
      <span className="truncate pl-5.5 text-xs text-attention">{parts.join(', ')}</span>
    </div>
  );
}

const nodeTypes = { agent: AgentCard };
