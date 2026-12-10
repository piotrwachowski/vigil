import { setupWorker } from 'msw/browser';

/** The browser tests' mock API (MSW): handlers per test, nothing by default. */
export const worker = setupWorker();
