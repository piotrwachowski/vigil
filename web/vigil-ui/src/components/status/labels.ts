/** Status words shared by the status components and the views. */

const investigationLabels: Record<string, string> = {
  running: 'Investigating',
  awaiting_approval: 'Needs approval',
  awaiting_answer: 'Needs an answer',
  awaiting_review: 'Needs review',
  closed: 'Closed',
  completed: 'Completed',
};

export function investigationLabel(status: string): string {
  return investigationLabels[status] ?? status;
}

export const needsPerson = (status: string) => status.startsWith('awaiting_');

const verdicts: Record<string, string> = {
  true_positive: 'True positive',
  false_positive: 'False positive',
  benign: 'Benign',
  inconclusive: 'Inconclusive',
};

export function verdictLabel(classification: string): string {
  return verdicts[classification] ?? classification.replace(/_/g, ' ');
}
