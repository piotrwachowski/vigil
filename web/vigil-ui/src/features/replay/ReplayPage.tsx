import { Link, useNavigate } from '@tanstack/react-router';
import { RadioIcon } from 'lucide-react';
import { useCallback, useEffect, useMemo, useState } from 'react';
import { Button } from '@/components/ui/button';
import { Empty, EmptyDescription, EmptyHeader, EmptyTitle } from '@/components/ui/empty';
import { Skeleton } from '@/components/ui/skeleton';
import { Workspace } from '@/features/workspace/Workspace';
import { keyFrames, ReplayIndex } from '@/investigation/replay';
import { useInvestigation } from '@/investigation/useInvestigation';
import { ReplayControls, type Speed } from './ReplayControls';

/** Steps per second at 1× speed. */
const baseRate = 4;

/**
 * Investigation Replay: the workspace as it was after any step of the investigation's history, read-only. The cursor is
 * a position in the event log; the URL carries the event's sequence number, so a link opens that exact moment. The
 * execution graph, agent tree and timeline all follow the cursor.
 */
export function ReplayPage({ id, seq }: { id: string; seq?: number }) {
  const live = useInvestigation(id);
  const navigate = useNavigate();
  const index = useMemo(() => new ReplayIndex(id, live.events, 50), [id, live.events]);
  const frames = useMemo(() => keyFrames(index), [index]);
  const [position, setPosition] = useState<number | null>(null);
  const [playing, setPlaying] = useState(false);
  const [speed, setSpeed] = useState<Speed>(4);

  // Open at the linked step once the history has reached it (or the stream has ended), else at the first event.
  useEffect(() => {
    if (position !== null || !live.loaded || index.length === 0) return;
    if (seq === undefined) setPosition(1);
    else if (index.seqAt(index.length) >= seq || live.connection === 'ended') setPosition(index.positionOf(seq));
  }, [position, live.loaded, live.connection, index, seq]);

  const seek = useCallback((to: number) => setPosition(Math.max(0, Math.min(index.length, to))), [index.length]);

  // Playback.
  useEffect(() => {
    if (!playing) return;
    const timer = setInterval(() => {
      setPosition((p) => {
        const next = (p ?? 0) + 1;
        if (next >= index.length) setPlaying(false);
        return Math.min(next, index.length);
      });
    }, 1000 / (baseRate * speed));
    return () => clearInterval(timer);
  }, [playing, speed, index.length]);

  // Deep link: the URL follows the cursor while paused.
  const cursorSeq = position === null ? undefined : index.seqAt(position);
  useEffect(() => {
    if (playing || cursorSeq === undefined || cursorSeq === seq) return;
    void navigate({ to: '/investigations/$id/replay', params: { id }, search: { seq: cursorSeq }, replace: true });
  }, [playing, cursorSeq, seq, id, navigate]);

  // Keyboard: space plays and pauses, arrows step, shift+arrows jump between key moments.
  useEffect(() => {
    const onKey = (event: KeyboardEvent) => {
      const target = event.target as HTMLElement | null;
      if (position === null || target?.closest('input, textarea, select, [contenteditable], [role="slider"], button')) return;
      if (event.key === ' ') {
        event.preventDefault();
        setPlaying((p) => !p);
      } else if (event.key === 'ArrowRight' || event.key === 'ArrowLeft') {
        event.preventDefault();
        setPlaying(false);
        const forward = event.key === 'ArrowRight';
        if (event.shiftKey) {
          const frame = forward ? frames.find((f) => f.position > position) : [...frames].reverse().find((f) => f.position < position);
          if (frame) seek(frame.position);
        } else {
          seek(position + (forward ? 1 : -1));
        }
      }
    };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, [position, frames, seek]);

  if (live.connection === 'not-found') {
    return (
      <Empty className="h-full border-0">
        <EmptyHeader>
          <EmptyTitle>No investigation {id}</EmptyTitle>
          <EmptyDescription>There is nothing to replay under this id.</EmptyDescription>
        </EmptyHeader>
      </Empty>
    );
  }
  if (position === null) {
    return (
      <div className="flex flex-col gap-3 px-6 py-5" aria-busy="true" aria-label="Loading the history">
        <Skeleton className="h-7 w-2/3" />
        <Skeleton className="h-16 w-full" />
        <Skeleton className="h-64 w-full" />
      </div>
    );
  }

  const projection = index.at(position);
  const event = position > 0 ? index.events[position - 1] : null;
  const now = new Date(event?.occurredAt ?? projection.startedAt ?? Date.now());
  return (
    <Workspace
      projection={projection}
      events={index.events.slice(0, position)}
      evidence={<p className="px-6 py-5 text-sm text-muted-foreground">Findings and evidence are shown in the live view; the replay follows the event log.</p>}
      feed={{ kind: 'replay', at: index.seqAt(position), of: index.seqAt(index.length) }}
      now={now}
      actions={
        <Button variant="outline" size="sm" nativeButton={false} render={<Link to="/investigations/$id" params={{ id }} />}>
          <RadioIcon data-icon="inline-start" />
          Live view
        </Button>
      }
      controls={
        <ReplayControls
          position={position}
          length={index.length}
          seq={index.seqAt(position)}
          at={event?.occurredAt ?? null}
          frames={frames}
          playing={playing}
          speed={speed}
          onSeek={(to) => {
            setPlaying(false);
            seek(to);
          }}
          onPlaying={setPlaying}
          onSpeed={setSpeed}
        />
      }
    />
  );
}
