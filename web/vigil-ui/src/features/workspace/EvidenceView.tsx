import { useQuery } from '@tanstack/react-query';
import { ShieldCheckIcon, ShieldXIcon } from 'lucide-react';
import { useState } from 'react';
import { listOf } from '@/investigation/queries';
import { type EvidenceRecord, type FindingsRecord, listEvidence, listFindings } from '@/api/generated';
import { Empty, EmptyDescription, EmptyHeader, EmptyTitle } from '@/components/ui/empty';
import { Skeleton } from '@/components/ui/skeleton';
import { Entity } from '@/components/vigil/Entity';
import { EntityText } from '@/components/vigil/EntityText';
import { agentName, clock, percent } from '@/lib/format';
import { cn } from '@/lib/utils';

/**
 * Findings and evidence of a live investigation, reloaded whenever another agent reports back (`results` changes).
 * Evidence ids in findings link to the evidence they cite.
 */
export function LiveEvidence({ id, results }: { id: string; results: number }) {
  const findings = useQuery({
    queryKey: ['findings', id, results],
    queryFn: async () => listOf<FindingsRecord>(await listFindings({ path: { id } }), 'The findings'),
    placeholderData: (previous) => previous,
  });
  const evidence = useQuery({
    queryKey: ['evidence', id, results],
    queryFn: async () => listOf<EvidenceRecord>(await listEvidence({ path: { id } }), 'The evidence'),
    placeholderData: (previous) => previous,
  });

  if (findings.isPending || evidence.isPending) {
    return (
      <div className="flex flex-col gap-3 px-6 py-5">
        <Skeleton className="h-6 w-48" />
        <Skeleton className="h-40 w-full" />
      </div>
    );
  }
  return <EvidenceView findings={findings.data ?? []} evidence={evidence.data ?? []} />;
}

export function EvidenceView({ findings, evidence }: { findings: FindingsRecord[]; evidence: EvidenceRecord[] }) {
  const [selected, setSelected] = useState<string | null>(null);
  const show = (evidenceId: string) => {
    setSelected(evidenceId);
    document.getElementById(`evidence-${evidenceId}`)?.scrollIntoView({ block: 'center', behavior: 'smooth' });
  };

  if (findings.length === 0 && evidence.length === 0) {
    return (
      <Empty className="border-0 py-10">
        <EmptyHeader>
          <EmptyTitle>No findings yet</EmptyTitle>
          <EmptyDescription>As specialists report back, their observations, inferences and the evidence they cite appear here.</EmptyDescription>
        </EmptyHeader>
      </Empty>
    );
  }

  return (
    <div className="grid gap-8 px-6 py-5 xl:grid-cols-[minmax(0,3fr)_minmax(0,2fr)]">
      <section aria-labelledby="findings">
        <h2 id="findings" className="mb-3 text-base font-semibold">
          Findings
        </h2>
        <ol className="flex flex-col gap-4">
          {findings.map((f) => (
            <li key={f.artifactId} className="rounded-lg border bg-card px-4 py-3">
              <h3 className="font-medium">{agentName(f.agent)}</h3>
              {f.summary && (
                <p className="mt-1 text-muted-foreground">
                  <EntityText text={f.summary} />
                </p>
              )}
              {f.observations.length > 0 && (
                <Claims title="Observed" items={f.observations.map((o) => ({ text: o.statement, refs: o.evidenceRefs }))} onCite={show} />
              )}
              {f.inferences.length > 0 && (
                <Claims
                  title="Inferred"
                  items={f.inferences.map((i) => ({ text: i.statement, refs: i.evidenceRefs, confidence: i.confidence }))}
                  onCite={show}
                />
              )}
              {f.limitations.length > 0 && (
                <div className="mt-3">
                  <h4 className="text-xs font-medium text-muted-foreground">Limitations</h4>
                  <ul className="mt-1 list-disc pl-5 text-muted-foreground">
                    {f.limitations.map((l) => (
                      <li key={l}>{l}</li>
                    ))}
                  </ul>
                </div>
              )}
            </li>
          ))}
        </ol>
      </section>

      <section aria-labelledby="evidence">
        <h2 id="evidence" className="mb-3 text-base font-semibold">
          Evidence
        </h2>
        <ol className="flex flex-col gap-2">
          {evidence.map((e) => (
            <li
              key={e.evidenceId}
              id={`evidence-${e.evidenceId}`}
              className={cn('rounded-lg border bg-card px-3 py-2', selected === e.evidenceId && 'border-primary ring-2 ring-primary/30')}
            >
              <details open={selected === e.evidenceId}>
                <summary className="flex cursor-pointer items-center justify-between gap-3">
                  <Entity>{e.evidenceId}</Entity>
                  <span className="flex items-center gap-1.5 text-xs text-muted-foreground">
                    {e.intact ? (
                      <ShieldCheckIcon className="size-3.5" aria-label="Integrity check passed" role="img" />
                    ) : (
                      <span className="flex items-center gap-1 text-danger-text">
                        <ShieldXIcon className="size-3.5" aria-hidden />
                        Changed since collected
                      </span>
                    )}
                    {e.source}, {clock(e.collectedAt)}
                  </span>
                </summary>
                <pre className="mt-2 overflow-x-auto rounded-sm bg-surface p-2 font-mono text-xs whitespace-pre-wrap">{pretty(e.content)}</pre>
              </details>
            </li>
          ))}
        </ol>
      </section>
    </div>
  );
}

function Claims({
  title,
  items,
  onCite,
}: {
  title: string;
  items: { text: string; refs: string[]; confidence?: number }[];
  onCite: (evidenceId: string) => void;
}) {
  return (
    <div className="mt-3">
      <h4 className="text-xs font-medium text-muted-foreground">{title}</h4>
      <ul className="mt-1 flex flex-col gap-1.5">
        {items.map((item, i) => (
          <li key={i}>
            <EntityText text={item.text} />
            {item.confidence !== undefined && <span className="text-muted-foreground tabular-nums"> ({percent(item.confidence)} confidence)</span>}
            {item.refs.length > 0 && (
              <span className="ml-1 inline-flex flex-wrap gap-1 align-middle">
                {item.refs.map((ref) => (
                  <button
                    key={ref}
                    type="button"
                    onClick={() => onCite(ref)}
                    className="inline-flex min-h-6 min-w-6 items-center rounded-sm px-1.5 text-xs text-primary hover:bg-accent hover:underline"
                  >
                    <Entity>{ref}</Entity>
                  </button>
                ))}
              </span>
            )}
          </li>
        ))}
      </ul>
    </div>
  );
}

function pretty(content: string): string {
  try {
    return JSON.stringify(JSON.parse(content), null, 2);
  } catch {
    return content;
  }
}
