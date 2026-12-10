import { CheckIcon, MessageCircleQuestionIcon, ShieldAlertIcon, UndoIcon, XIcon } from 'lucide-react';
import { type ReactNode, type SyntheticEvent, useState } from 'react';
import type { InvestigationProjection, ProjectedAction, ProjectedHumanTask } from '@/api/generated';
import { Verdict } from '@/components/status/Status';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { Checkbox } from '@/components/ui/checkbox';
import { Empty, EmptyDescription, EmptyHeader, EmptyTitle } from '@/components/ui/empty';
import { Field, FieldContent, FieldDescription, FieldGroup, FieldLabel } from '@/components/ui/field';
import { Spinner } from '@/components/ui/spinner';
import { Textarea } from '@/components/ui/textarea';
import { ToggleGroup, ToggleGroupItem } from '@/components/ui/toggle-group';
import { Entity } from '@/components/vigil/Entity';
import { EntityText } from '@/components/vigil/EntityText';
import { actionName, percent, relative } from '@/lib/format';

/** What the analyst can do from the workspace. Absent when the view is read-only (a replay). */
export type HumanCommands = {
  decide: (actionId: string, decision: 'approve' | 'reject', reason: string) => Promise<void>;
  answer: (requestId: string, answer: string) => Promise<void>;
  review: (verdict: 'accept' | 'reject' | 'request_more', reason: string, instructions?: string, lesson?: Lesson) => Promise<void>;
};

/** A correction the analyst keeps for the agents (persistent memory), with the verdict they say is right if they name one. */
export type Lesson = { correctClassification?: 'true_positive' | 'false_positive' | 'inconclusive' };

/** Everything waiting for a person, oldest first: the reason the analyst is here. */
export function NeedsYou({ projection, commands, now }: { projection: InvestigationProjection; commands?: HumanCommands; now: Date }) {
  const tasks = [...projection.pending].sort((a, b) => a.requestedAt.localeCompare(b.requestedAt));
  if (tasks.length === 0) {
    return (
      <Empty className="border-0 py-8">
        <EmptyHeader>
          <EmptyTitle className="text-sm">Nothing needs you</EmptyTitle>
          <EmptyDescription className="text-xs">
            {projection.status === 'closed' || projection.status === 'completed'
              ? 'This investigation is finished.'
              : 'The agents are working. Approvals, questions and the report will appear here.'}
          </EmptyDescription>
        </EmptyHeader>
      </Empty>
    );
  }

  return (
    <ol className="flex flex-col" aria-label="Waiting for you">
      {tasks.map((task) => (
        <li key={`${task.kind}:${task.id}`} className="border-b px-4 py-4 last:border-b-0">
          {task.kind === 'approval' ? (
            <ApprovalTask task={task} action={projection.actions.find((a) => a.id === task.id)} commands={commands} now={now} />
          ) : task.kind === 'information' ? (
            <QuestionTask task={task} commands={commands} now={now} />
          ) : (
            <ReviewTask task={task} projection={projection} commands={commands} now={now} />
          )}
        </li>
      ))}
    </ol>
  );
}

function TaskHeading({ icon: Icon, title, task, now }: { icon: typeof CheckIcon; title: ReactNode; task: ProjectedHumanTask; now: Date }) {
  return (
    <div className="flex items-start justify-between gap-3">
      <h3 className="flex items-center gap-2 text-sm font-medium">
        <Icon className="size-4 shrink-0 text-attention-mark" aria-hidden />
        <span>{title}</span>
      </h3>
      <div className="flex shrink-0 items-center gap-1.5 text-xs text-muted-foreground">
        {task.escalated && <Badge variant="attention">Escalated</Badge>}
        {task.dueAt && (
          <span title={task.dueAt} className="tabular-nums">
            Due {relative(task.dueAt, now)}
          </span>
        )}
      </div>
    </div>
  );
}

function useSubmit() {
  const [busy, setBusy] = useState<string | null>(null);
  const run = async (key: string, work: () => Promise<void>) => {
    setBusy(key);
    try {
      await work();
    } catch {
      // Already reported (toast); the form keeps what the analyst typed.
    } finally {
      setBusy(null);
    }
  };
  return { busy, run };
}

function ApprovalTask({ task, action, commands, now }: { task: ProjectedHumanTask; action?: ProjectedAction; commands?: HumanCommands; now: Date }) {
  const [reason, setReason] = useState('');
  const { busy, run } = useSubmit();
  const reasonId = `reason-${task.id}`;
  const decide = (decision: 'approve' | 'reject') => (event: SyntheticEvent) => {
    event.preventDefault();
    if (commands && reason.trim()) void run(decision, () => commands.decide(task.id, decision, reason.trim()));
  };

  return (
    <form className="flex flex-col gap-3" onSubmit={decide('approve')}>
      <TaskHeading
        icon={ShieldAlertIcon}
        task={task}
        now={now}
        title={
          <>
            {actionName(action?.kind ?? '')} <Entity>{action?.target ?? task.id}</Entity>
          </>
        }
      />
      {/* The agent's own words, which untrusted telemetry may have steered: labelled, so they never read as a fact or a
          colleague's advice. */}
      {action?.reason && (
        <p className="text-sm text-foreground/90">
          <span className="text-xs font-medium text-muted-foreground">Agent&apos;s rationale (unverified): </span>
          <EntityText text={action.reason} />
        </p>
      )}
      {action && action.evidence.length > 0 && (
        <p className="flex flex-wrap items-center gap-1.5 text-xs text-muted-foreground">
          Evidence
          {action.evidence.map((id) => (
            <Entity key={id} className="text-foreground">
              {id}
            </Entity>
          ))}
        </p>
      )}
      {commands && (
        <FieldGroup className="gap-2">
          <Field>
            <FieldLabel htmlFor={reasonId}>Reason (recorded with your decision)</FieldLabel>
            <Textarea id={reasonId} rows={2} value={reason} onChange={(e) => setReason(e.target.value)} required />
          </Field>
          <div className="flex gap-2">
            <Button type="submit" disabled={!reason.trim() || busy !== null}>
              {busy === 'approve' ? <Spinner data-icon="inline-start" /> : <CheckIcon data-icon="inline-start" />}
              Approve containment
            </Button>
            <Button type="button" variant="outline" disabled={!reason.trim() || busy !== null} onClick={decide('reject')}>
              {busy === 'reject' ? <Spinner data-icon="inline-start" /> : <XIcon data-icon="inline-start" />}
              Reject
            </Button>
          </div>
        </FieldGroup>
      )}
    </form>
  );
}

function QuestionTask({ task, commands, now }: { task: ProjectedHumanTask; commands?: HumanCommands; now: Date }) {
  const [answer, setAnswer] = useState('');
  const { busy, run } = useSubmit();
  const answerId = `answer-${task.id}`;
  return (
    <form
      className="flex flex-col gap-3"
      onSubmit={(event) => {
        event.preventDefault();
        if (commands && answer.trim()) void run('answer', () => commands.answer(task.id, answer.trim()));
      }}
    >
      <TaskHeading icon={MessageCircleQuestionIcon} task={task} now={now} title="The SOC manager asks" />
      <p className="text-sm">
        <EntityText text={task.summary} />
      </p>
      {commands && (
        <FieldGroup className="gap-2">
          <Field>
            <FieldLabel htmlFor={answerId}>Your answer</FieldLabel>
            <Textarea id={answerId} rows={2} value={answer} onChange={(e) => setAnswer(e.target.value)} required />
            <FieldDescription>Unanswered questions expire; the investigation then continues without the answer.</FieldDescription>
          </Field>
          <Button type="submit" className="self-start" disabled={!answer.trim() || busy !== null}>
            {busy && <Spinner data-icon="inline-start" />}
            Send answer
          </Button>
        </FieldGroup>
      )}
    </form>
  );
}

function ReviewTask({ task, projection, commands, now }: { task: ProjectedHumanTask; projection: InvestigationProjection; commands?: HumanCommands; now: Date }) {
  const [note, setNote] = useState('');
  const [teach, setTeach] = useState(false);
  const [correct, setCorrect] = useState<Lesson['correctClassification']>();
  const { busy, run } = useSubmit();
  const report = projection.report;
  const noteId = `note-${task.id}`;
  const teachId = `teach-${task.id}`;
  const review = (verdict: 'accept' | 'reject' | 'request_more') => {
    const lesson = teach && verdict !== 'accept' ? { correctClassification: correct } : undefined;
    if (commands && note.trim()) void run(verdict, () => commands.review(verdict, note.trim(), verdict === 'request_more' ? note.trim() : undefined, lesson));
  };

  return (
    <form
      className="flex flex-col gap-3"
      onSubmit={(event) => {
        event.preventDefault();
        // A lesson comes from a correction: with "teach" ticked, Enter does not accept the report.
        if (!teach) review('accept');
      }}
    >
      <TaskHeading icon={CheckIcon} task={task} now={now} title="Review the report" />
      {report?.classification && (
        <p className="flex items-center gap-3 text-sm">
          <Verdict classification={report.classification} />
          <span className="text-muted-foreground tabular-nums">{percent(report.confidence)} confidence</span>
        </p>
      )}
      {report?.summary && (
        <p className="line-clamp-4 text-sm text-muted-foreground">
          <EntityText text={report.summary} />
        </p>
      )}
      {commands && (
        <FieldGroup className="gap-2">
          <Field>
            <FieldLabel htmlFor={noteId}>Your note (the reason, or what to investigate next)</FieldLabel>
            <Textarea id={noteId} rows={2} value={note} onChange={(e) => setNote(e.target.value)} required />
          </Field>
          <Field orientation="horizontal">
            <Checkbox id={teachId} checked={teach} onCheckedChange={(checked) => setTeach(checked === true)} />
            <FieldContent>
              <FieldLabel htmlFor={teachId}>Teach the agents</FieldLabel>
              <FieldDescription>Keep this correction as a lesson for future investigations. Only when you send the report back or reject it.</FieldDescription>
            </FieldContent>
          </Field>
          {teach && (
            <Field>
              <FieldLabel id={`${teachId}-verdict`}>The right verdict (optional)</FieldLabel>
              <ToggleGroup
                value={correct ? [correct] : []}
                onValueChange={(value) => setCorrect(value[0] as Lesson['correctClassification'])}
                variant="outline"
                size="sm"
                aria-labelledby={`${teachId}-verdict`}
              >
                <ToggleGroupItem value="true_positive">True positive</ToggleGroupItem>
                <ToggleGroupItem value="false_positive">False positive</ToggleGroupItem>
                <ToggleGroupItem value="inconclusive">Inconclusive</ToggleGroupItem>
              </ToggleGroup>
            </Field>
          )}
          <div className="flex flex-wrap gap-2">
            <Button type="submit" disabled={!note.trim() || busy !== null || teach}>
              {busy === 'accept' ? <Spinner data-icon="inline-start" /> : <CheckIcon data-icon="inline-start" />}
              Accept report
            </Button>
            <Button type="button" variant="outline" disabled={!note.trim() || busy !== null} onClick={() => review('request_more')}>
              {busy === 'request_more' ? <Spinner data-icon="inline-start" /> : <UndoIcon data-icon="inline-start" />}
              Send back to agents
            </Button>
            <Button type="button" variant="ghost" disabled={!note.trim() || busy !== null} onClick={() => review('reject')}>
              {busy === 'reject' ? <Spinner data-icon="inline-start" /> : <XIcon data-icon="inline-start" />}
              Reject report
            </Button>
          </div>
        </FieldGroup>
      )}
    </form>
  );
}
