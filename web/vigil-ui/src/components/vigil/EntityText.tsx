import { Fragment } from 'react';
import { Entity } from './Entity';

/**
 * Entity values inside free text (alerts, reasons, summaries): IPv4 addresses, host names like LAPTOP-7 or WS-ADMIN-3,
 * accounts like j.doe, executables, and evidence ids. Each is kept on one line. In running text they stay in the text
 * face (a sentence full of monospace reads as noise); `mono` sets them as {@link Entity} where values stand apart.
 */
const pattern = new RegExp(
  [
    String.raw`\b(?:\d{1,3}\.){3}\d{1,3}\b`, // IPv4
    String.raw`\b[A-Z][A-Z0-9]*(?:-[A-Z0-9]+)+\b`, // HOST-NAMES
    String.raw`\bev-[a-z]+-\d+\b`, // evidence ids
    String.raw`\b[\w-]+\.(?:exe|dll|ps1|docm|xlsm|js|vbs|bat)\b`, // executables and documents
    String.raw`\b[a-z]+\.[a-z]+\b(?!\w|\.\w)(?<!\.(?:exe|com|net|org|example))`, // accounts (j.doe), also before a full stop
  ].join('|'),
  'g',
);

export function EntityText({ text, mono = false }: { text: string; mono?: boolean }) {
  const parts: (string | { entity: string })[] = [];
  let last = 0;
  for (const match of text.matchAll(pattern)) {
    if (match.index > last) parts.push(text.slice(last, match.index));
    parts.push({ entity: match[0] });
    last = match.index + match[0].length;
  }
  if (last < text.length) parts.push(text.slice(last));

  return (
    <>
      {parts.map((part, i) =>
        typeof part === 'string' ? (
          <Fragment key={i}>{part}</Fragment>
        ) : mono ? (
          <Entity key={i} className="whitespace-nowrap">
            {part.entity}
          </Entity>
        ) : (
          <span key={i} className="whitespace-nowrap" translate="no">
            {part.entity}
          </span>
        ),
      )}
    </>
  );
}
