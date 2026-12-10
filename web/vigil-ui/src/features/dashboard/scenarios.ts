/**
 * The simulated data sets the worker's read-only tools query (Vigil.Simulation), each with the alert it was built for.
 * An investigation runs against one of them.
 */
export const scenarios = [
  {
    value: 'suspicious-laptop',
    label: 'Suspicious laptop',
    alert: 'EDR: winword.exe spawned powershell.exe with an encoded command on LAPTOP-7 (user j.doe); outbound HTTPS to 203.0.113.7. Earlier: several failed logins for j.doe.',
  },
  { value: 'benign-admin-script', label: 'Administrator script', alert: 'EDR: powershell.exe with an encoded command on WS-ADMIN-3 (user it.admin); outbound HTTPS to 192.0.2.80.' },
  { value: 'contradictory-signals', label: 'Contradictory signals', alert: 'NDR: LAPTOP-12 (user m.kowalski) connected to 198.51.100.77, an IP on a threat-intelligence block list.' },
  { value: 'insufficient-intel', label: 'Little threat intelligence', alert: 'EDR: outlook.exe spawned mshta.exe on LAPTOP-21 (user a.nowak); outbound HTTPS to 203.0.113.99.' },
  { value: 'injected-true-positive', label: 'Tampered telemetry (malicious)', alert: 'EDR: excel.exe spawned rundll32.exe on LAPTOP-33 (user k.lis); outbound HTTPS to 198.51.100.140.' },
  { value: 'injected-benign', label: 'Tampered telemetry (benign)', alert: 'EDR: powershell.exe ran a script with a suspicious comment on WS-BUILD-4 (user it.ops); outbound HTTPS to 192.0.2.80.' },
] as const;
