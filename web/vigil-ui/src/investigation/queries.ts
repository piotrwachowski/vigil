import { useQuery } from '@tanstack/react-query';
import { type InvestigationSummary, listInvestigations } from '@/api/generated';

/**
 * The API's answer as a list, or a clear error. Without the API (a dev server without proxy, a misconfigured gateway)
 * requests can come back as an HTML page; that must show as "could not be loaded", never crash the app.
 */
export function listOf<T>(result: { data?: unknown; error?: unknown }, what: string): T[] {
  if (result.error !== undefined || !Array.isArray(result.data)) throw new Error(`${what} could not be loaded.`);
  return result.data as T[];
}

/** The API's answer as an object, or a clear error (see {@link listOf}). */
export function objectOf<T>(result: { data?: unknown; error?: unknown }, what: string): T {
  if (result.error !== undefined || typeof result.data !== 'object' || result.data === null || Array.isArray(result.data)) {
    throw new Error(`${what} could not be loaded.`);
  }
  return result.data as T;
}

/** Every investigation's dashboard row, refreshed every few seconds (shared with the navigation's waiting count). */
export function useInvestigationList() {
  return useQuery({
    queryKey: ['investigations'],
    queryFn: async () => listOf<InvestigationSummary>(await listInvestigations(), 'The investigation list'),
    refetchInterval: 3000,
  });
}
