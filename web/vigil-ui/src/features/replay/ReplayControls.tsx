import {
  ChevronFirstIcon,
  ChevronLastIcon,
  FlagIcon,
  GavelIcon,
  GitForkIcon,
  PauseIcon,
  PlayIcon,
  ShieldAlertIcon,
  SkipBackIcon,
  SkipForwardIcon,
  SplitIcon,
  StepBackIcon,
  StepForwardIcon,
  SwordsIcon,
} from 'lucide-react';
import { Button } from '@/components/ui/button';
import { Slider } from '@/components/ui/slider';
import { ToggleGroup, ToggleGroupItem } from '@/components/ui/toggle-group';
import type { KeyFrame, KeyFrameKind } from '@/investigation/replay';
import { clock } from '@/lib/format';
import { cn } from '@/lib/utils';

const speeds = [1, 4, 16] as const;
export type Speed = (typeof speeds)[number];

const kindIcons: Record<KeyFrameKind, typeof FlagIcon> = {
  start: PlayIcon,
  delegation: GitForkIcon,
  'fan-out': SplitIcon,
  conflict: SwordsIcon,
  approval: ShieldAlertIcon,
  decision: GavelIcon,
  synthesis: FlagIcon,
  completed: FlagIcon,
};

/** Replay transport: scrubber with key-moment ticks, play/pause, speed, steps and jumps between key moments. */
export function ReplayControls({
  position,
  length,
  seq,
  at,
  frames,
  playing,
  speed,
  onSeek,
  onPlaying,
  onSpeed,
}: {
  position: number;
  length: number;
  seq: number;
  at: string | null;
  frames: KeyFrame[];
  playing: boolean;
  speed: Speed;
  onSeek: (position: number) => void;
  onPlaying: (playing: boolean) => void;
  onSpeed: (speed: Speed) => void;
}) {
  const previousFrame = [...frames].reverse().find((f) => f.position < position);
  const nextFrame = frames.find((f) => f.position > position);
  const currentFrame = [...frames].reverse().find((f) => f.position <= position);
  const percent = (p: number) => (length === 0 ? 0 : (p / length) * 100);

  return (
    <div className="flex min-w-0 flex-col gap-3 border-b px-6 py-3" role="group" aria-label="Replay">
      <div className="flex flex-wrap items-center gap-2">
        <Button variant="outline" size="icon-sm" onClick={() => onSeek(0)} aria-label="To the start" disabled={position === 0}>
          <ChevronFirstIcon />
        </Button>
        <Button variant="outline" size="icon-sm" onClick={() => previousFrame && onSeek(previousFrame.position)} disabled={!previousFrame} aria-label="Previous key moment">
          <SkipBackIcon />
        </Button>
        <Button variant="outline" size="icon-sm" onClick={() => onSeek(position - 1)} disabled={position === 0} aria-label="Previous step">
          <StepBackIcon />
        </Button>
        <Button size="sm" onClick={() => onPlaying(!playing)} disabled={!playing && position >= length} aria-label={playing ? 'Pause' : 'Play'} className="w-20">
          {playing ? <PauseIcon data-icon="inline-start" /> : <PlayIcon data-icon="inline-start" />}
          {playing ? 'Pause' : 'Play'}
        </Button>
        <Button variant="outline" size="icon-sm" onClick={() => onSeek(position + 1)} disabled={position >= length} aria-label="Next step">
          <StepForwardIcon />
        </Button>
        <Button variant="outline" size="icon-sm" onClick={() => nextFrame && onSeek(nextFrame.position)} disabled={!nextFrame} aria-label="Next key moment">
          <SkipForwardIcon />
        </Button>
        <Button variant="outline" size="icon-sm" onClick={() => onSeek(length)} aria-label="To the end" disabled={position >= length}>
          <ChevronLastIcon />
        </Button>
        <ToggleGroup value={[String(speed)]} onValueChange={(v) => v[0] && onSpeed(Number(v[0]) as Speed)} variant="outline" size="sm" aria-label="Speed">
          {speeds.map((s) => (
            <ToggleGroupItem key={s} value={String(s)} aria-label={`${s} times speed`}>
              {s}×
            </ToggleGroupItem>
          ))}
        </ToggleGroup>
        <p className="ml-auto text-sm text-muted-foreground tabular-nums" aria-live="polite">
          Step {position} of {length}
          {seq > 0 && `, event ${seq}`}
          {at && `, ${clock(at)}`}
        </p>
      </div>

      <div className="relative pt-3">
        <div className="pointer-events-none absolute inset-x-0 top-0 h-2" aria-hidden>
          {frames
            .filter((f) => f.kind !== 'delegation')
            .map((f) => (
              <span
                key={`${f.kind}-${f.position}`}
                className={cn('absolute top-0 h-2 w-px', f.kind === 'conflict' || f.kind === 'approval' || f.kind === 'decision' ? 'bg-attention-mark' : 'bg-muted-foreground')}
                style={{ left: `${percent(f.position)}%` }}
              />
            ))}
        </div>
        <Slider
          value={[position]}
          min={0}
          max={Math.max(length, 1)}
          step={1}
          onValueChange={(value) => onSeek(Array.isArray(value) ? (value[0] ?? 0) : (value as number))}
          aria-label="Replay position"
        />
      </div>

      <ol className="flex min-w-0 gap-1.5 overflow-x-auto pb-1" aria-label="Key moments">
        {frames
          .filter((f) => f.kind !== 'delegation' || frames.filter((x) => x.kind === 'delegation').indexOf(f) < 3)
          .map((f) => {
            const Icon = kindIcons[f.kind];
            const current = currentFrame === f;
            return (
              <li key={`${f.kind}-${f.position}`}>
                <Button
                  variant={current ? 'secondary' : 'ghost'}
                  size="sm"
                  onClick={() => onSeek(f.position)}
                  aria-current={current ? 'step' : undefined}
                  className="whitespace-nowrap"
                >
                  <Icon data-icon="inline-start" />
                  {f.label}
                </Button>
              </li>
            );
          })}
      </ol>
    </div>
  );
}
