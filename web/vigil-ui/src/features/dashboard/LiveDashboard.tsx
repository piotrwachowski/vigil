import { Link } from '@tanstack/react-router';
import { Alert, AlertDescription, AlertTitle } from '@/components/ui/alert';
import { Skeleton } from '@/components/ui/skeleton';
import { useInvestigationList } from '@/investigation/queries';
import { useNow } from '@/investigation/useInvestigation';
import { Dashboard } from './Dashboard';
import { NewInvestigation } from './NewInvestigation';

export function LiveDashboard() {
  const list = useInvestigationList();
  const now = useNow(10_000);

  if (list.isPending) {
    return (
      <div className="flex flex-col gap-3 px-6 py-5" aria-busy="true" aria-label="Loading investigations">
        <Skeleton className="h-7 w-48" />
        <Skeleton className="h-64 w-full" />
      </div>
    );
  }

  if (list.isError) {
    return (
      <div className="px-6 py-5">
        <Alert variant="destructive">
          <AlertTitle>Investigations could not be loaded</AlertTitle>
          <AlertDescription>
            The API did not answer. Check that it runs (aspire run); this page retries every few seconds.
            {import.meta.env.DEV && (
              <>
                {' '}
                Without a backend, the{' '}
                <a href="/preview" className="font-medium underline underline-offset-4">
                  preview of recorded investigations
                </a>{' '}
                shows the views.
              </>
            )}
          </AlertDescription>
        </Alert>
      </div>
    );
  }

  return (
    <Dashboard
      investigations={list.data}
      now={now}
      actions={<NewInvestigation />}
      renderLink={(id, className, children) => (
        <Link to="/investigations/$id" params={{ id }} className={className}>
          {children}
        </Link>
      )}
    />
  );
}
