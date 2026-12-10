import { createRootRoute, createRoute, createRouter, lazyRouteComponent, type AnyRoute, type RouterHistory } from '@tanstack/react-router';
import { AgentCatalog } from '@/features/agents/AgentCatalog';
import { LiveDashboard } from '@/features/dashboard/LiveDashboard';
import { MemoryPage } from '@/features/memory/MemoryPage';
import { Inbox } from '@/features/inbox/Inbox';
import { ReplayPage } from '@/features/replay/ReplayPage';
import { LiveWorkspace } from '@/features/workspace/LiveWorkspace';
import { Root } from './Root';

const rootRoute = createRootRoute({ component: Root });

const dashboardRoute = createRoute({
  getParentRoute: () => rootRoute,
  path: '/',
  component: LiveDashboard,
});

const investigationRoute = createRoute({
  getParentRoute: () => rootRoute,
  path: '/investigations/$id',
  component: function InvestigationPage() {
    const { id } = investigationRoute.useParams();
    return <LiveWorkspace key={id} id={id} />;
  },
});

const replayRoute = createRoute({
  getParentRoute: () => rootRoute,
  path: '/investigations/$id/replay',
  validateSearch: (search: Record<string, unknown>): { seq?: number } =>
    search.seq === undefined || Number.isNaN(Number(search.seq)) ? {} : { seq: Number(search.seq) },
  component: function ReplayRoute() {
    const { id } = replayRoute.useParams();
    const { seq } = replayRoute.useSearch();
    return <ReplayPage key={id} id={id} seq={seq} />;
  },
});

const approvalsRoute = createRoute({
  getParentRoute: () => rootRoute,
  path: '/approvals',
  component: Inbox,
});

const agentsRoute = createRoute({
  getParentRoute: () => rootRoute,
  path: '/agents',
  component: AgentCatalog,
});

const memoryRoute = createRoute({
  getParentRoute: () => rootRoute,
  path: '/memory',
  component: MemoryPage,
});

// Development only (removed from production builds): the views rendered from recorded runs.
const previewRoutes: AnyRoute[] = [];
if (import.meta.env.DEV) {
  previewRoutes.push(
    createRoute({
      getParentRoute: () => rootRoute,
      path: '/preview',
      component: lazyRouteComponent(() => import('@/features/preview/PreviewPages'), 'PreviewDashboard'),
    }),
    createRoute({
      getParentRoute: () => rootRoute,
      path: '/preview/$name',
      validateSearch: (search: Record<string, unknown>): { at?: number } => (search.at === undefined ? {} : { at: Number(search.at) }),
      component: lazyRouteComponent(() => import('@/features/preview/PreviewPages'), 'PreviewWorkspace'),
    }),
  );
}

const routeTree = rootRoute.addChildren([dashboardRoute, investigationRoute, replayRoute, approvalsRoute, agentsRoute, memoryRoute, ...previewRoutes]);

/** The app's router; tests pass a memory history to start at any page. */
export function createAppRouter(history?: RouterHistory) {
  return createRouter({ routeTree, history, defaultPreload: 'intent' });
}

export const router = createAppRouter();

declare module '@tanstack/react-router' {
  interface Register {
    router: typeof router;
  }
}
