import { needsPerson } from '@/components/status/labels';
import { useInvestigationList } from '@/investigation/queries';
import { AppShell } from './AppShell';

/** The app frame, with the number of investigations waiting for the analyst in the navigation. */
export function Root() {
  const list = useInvestigationList();
  const waiting = (list.data ?? []).filter((i) => needsPerson(i.status)).length;
  return <AppShell waiting={waiting} />;
}
