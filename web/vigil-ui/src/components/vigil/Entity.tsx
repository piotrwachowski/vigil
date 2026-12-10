import type { ComponentProps } from 'react';
import { cn } from '@/lib/utils';

/**
 * An entity value as it appears in telemetry: a host, user, IP, hash or id. Set in Atkinson Hyperlegible Mono, whose
 * glyphs keep 0/O and l/1/I apart; never used for labels.
 */
export function Entity({ className, ...props }: ComponentProps<'span'>) {
  return <span className={cn('font-mono text-[0.92em] tracking-tight', className)} translate="no" {...props} />;
}
