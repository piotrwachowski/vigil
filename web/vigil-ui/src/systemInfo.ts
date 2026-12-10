export interface SystemInfo {
  service: string;
  version: string;
}

/** Short, human-readable status line for the API's /api/system/info response. */
export function describeSystem(info: SystemInfo): string {
  const version = info.version.split('+')[0] || 'unknown';
  return `${info.service} ${version}`;
}

export async function fetchSystemInfo(signal?: AbortSignal): Promise<SystemInfo> {
  const response = await fetch('/api/system/info', { signal });
  if (!response.ok) {
    throw new Error(`API returned ${response.status}`);
  }
  return (await response.json()) as SystemInfo;
}
