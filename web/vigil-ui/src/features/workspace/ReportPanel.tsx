import type { InvestigationProjection, ProjectedReport } from '@/api/generated';
import { Verdict } from '@/components/status/Status';
import { EntityText } from '@/components/vigil/EntityText';
import { percent } from '@/lib/format';

/**
 * The report as a document: 16/28 within a 68-character measure on a sheet, the one place long-form reading happens.
 * Labelled as generated.
 */
export function ReportSheet({ projection }: { projection: InvestigationProjection }) {
  const report = projection.report;
  return (
    <div className="px-6 py-6">
      <article className="mx-auto max-w-[46rem] rounded-lg border bg-sheet px-10 py-8" aria-labelledby="report-title">
        <p className="text-xs text-muted-foreground">Written by the SOC manager agent. Review it before you act on it.</p>
        <h2 id="report-title" className="mt-1 text-lg font-semibold">
          {report ? `Report, version ${projection.previousReports.length + 1}` : 'Report'}
        </h2>
        {report ? (
          <>
            <ReportFacts report={report} disposition={projection.disposition} />
            {report.summary && (
              <p className="mt-6 max-w-[68ch] text-base leading-7">
                <EntityText text={report.summary} />
              </p>
            )}
            {projection.previousReports.length > 0 && (
              <section className="mt-8 border-t pt-4" aria-labelledby="earlier">
                <h3 id="earlier" className="text-sm font-semibold">
                  Earlier versions
                </h3>
                <ol className="mt-2 flex flex-col gap-3">
                  {projection.previousReports.map((previous, i) => (
                    <li key={previous.subject} className="text-sm text-muted-foreground">
                      Version {i + 1}, sent back for more work: {previous.summary}
                    </li>
                  ))}
                </ol>
              </section>
            )}
          </>
        ) : (
          <p className="mt-4 max-w-[68ch] text-base leading-7 text-muted-foreground">
            The SOC manager writes the report once the specialists have reported back. You review it here and in Needs you.
          </p>
        )}
      </article>
    </div>
  );
}

function ReportFacts({ report, disposition }: { report: ProjectedReport; disposition: string | null }) {
  return (
    <dl className="mt-4 flex flex-wrap gap-x-8 gap-y-2 border-y py-3 text-sm">
      <div className="flex flex-col gap-1">
        <dt className="text-xs text-muted-foreground">Verdict</dt>
        <dd>
          <Verdict classification={report.classification} />
        </dd>
      </div>
      {report.confidence !== null && (
        <div className="flex flex-col gap-1">
          <dt className="text-xs text-muted-foreground">Confidence</dt>
          <dd className="tabular-nums">{percent(report.confidence)}</dd>
        </div>
      )}
      <div className="flex flex-col gap-1">
        <dt className="text-xs text-muted-foreground">Analyst review</dt>
        <dd>{disposition === 'Accepted' ? 'Accepted' : disposition === 'Rejected' ? 'Rejected' : 'Not reviewed yet'}</dd>
      </div>
    </dl>
  );
}
