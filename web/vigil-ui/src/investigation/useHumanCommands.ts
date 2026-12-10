import { useQueryClient } from '@tanstack/react-query';
import { useMemo } from 'react';
import { answerQuestion, decideAction, submitReview } from '@/api/generated';
import { toast } from '@/components/ui/toast';
import type { HumanCommands } from '@/features/workspace/NeedsYou';

type Problem = { title?: string | null; detail?: string | null };

/** The workflow's own words when it refuses a command (ProblemDetails), else a plain description. */
export function problemText(error: unknown, fallback: string): string {
  const problem = error as Problem | undefined;
  return problem?.detail ?? problem?.title ?? fallback;
}

/**
 * The analyst's commands for one investigation, through the generated client. Every submission carries an
 * `Idempotency-Key`, so a double click or a retried request is decided once. The outcome arrives on the event
 * stream like everything else; a refusal (409) or error is shown with the workflow's reason and rethrown to the form.
 */
export function useHumanCommands(id: string): HumanCommands {
  const queries = useQueryClient();
  return useMemo(() => {
    const run = async (what: string, done: string, call: (key: string) => Promise<{ error?: unknown; response?: Response }>) => {
      const { error, response } = await call(crypto.randomUUID());
      if (error !== undefined || (response && !response.ok)) {
        toast.add({ title: `${what} was not recorded`, description: problemText(error, `The API answered ${response?.status ?? 'nothing'}.`), type: 'error' });
        throw new Error(what);
      }
      toast.add({ title: done, type: 'success' });
      // The dashboard row and the waiting count change with the decision; refresh them now rather than at the next poll.
      void queries.invalidateQueries({ queryKey: ['investigations'] });
      void queries.invalidateQueries({ queryKey: ['investigation', id] });
    };

    return {
      decide: (actionId, decision, reason) =>
        run('The decision', decision === 'approve' ? 'Approved' : 'Rejected', (key) =>
          decideAction({ path: { id, actionId }, body: { decision, reason }, headers: { 'Idempotency-Key': key } }),
        ),
      answer: (requestId, answer) =>
        run('The answer', 'Answer sent', (key) => answerQuestion({ path: { id, requestId }, body: { answer }, headers: { 'Idempotency-Key': key } })),
      review: (verdict, reason, instructions, lesson) =>
        run('The review', verdict === 'accept' ? 'Report accepted' : verdict === 'reject' ? 'Report rejected' : 'Sent back to the agents', (key) =>
          submitReview({
            path: { id },
            body: { verdict, reason, instructions: instructions ?? null, teach: lesson !== undefined, correctClassification: lesson?.correctClassification ?? null },
            headers: { 'Idempotency-Key': key },
          }),
        ),
    };
  }, [id, queries]);
}
