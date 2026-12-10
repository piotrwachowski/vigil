import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { createMemoryHistory, RouterProvider } from '@tanstack/react-router';
import type { ReactNode } from 'react';
import { render } from 'vitest-browser-react';
import { createAppRouter } from '@/app/router';
import { Toaster } from '@/components/ui/toast';
import { TooltipProvider } from '@/components/ui/tooltip';

/** Renders a component with the app's providers (queries without retries, tooltips, toasts). */
export function renderWithProviders(ui: ReactNode) {
  const queries = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return render(
    <QueryClientProvider client={queries}>
      <TooltipProvider>
        <Toaster>{ui}</Toaster>
      </TooltipProvider>
    </QueryClientProvider>,
  );
}

/** Renders the whole app (shell, routes, live pages) at `path`, against whatever MSW handlers the test installed. */
export async function renderApp(path: string) {
  const router = createAppRouter(createMemoryHistory({ initialEntries: [path] }));
  const screen = await renderWithProviders(<RouterProvider router={router} />);
  return { screen, router };
}
