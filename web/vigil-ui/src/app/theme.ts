import { create } from 'zustand';

/** Light is the fallback; dark is the paired dark theme; system follows the OS. */
export type ThemeChoice = 'light' | 'dark' | 'system';
export type FontChoice = 'standard' | 'hyperlegible';
/** Table density: comfortable (40px rows) by default; compact (32px) for the dashboard and agent tree only. */
export type Density = 'comfortable' | 'compact';

const themeKey = 'vigil.theme';
const fontKey = 'vigil.font';
const densityKey = 'vigil.density';

const systemDark = () => typeof window !== 'undefined' && window.matchMedia?.('(prefers-color-scheme: dark)').matches;

function stored<T extends string>(key: string, allowed: readonly T[], fallback: T): T {
  const value = typeof localStorage !== 'undefined' ? localStorage.getItem(key) : null;
  return allowed.includes(value as T) ? (value as T) : fallback;
}

/** Applies the settings to the document: the `.dark` class switches every colour token, `data-font` the face. */
export function applyAppearance(theme: ThemeChoice, font: FontChoice) {
  const dark = theme === 'dark' || (theme === 'system' && systemDark());
  document.documentElement.classList.toggle('dark', dark);
  if (font === 'hyperlegible') document.documentElement.dataset.font = 'hyperlegible';
  else delete document.documentElement.dataset.font;
}

type AppearanceState = {
  theme: ThemeChoice;
  font: FontChoice;
  density: Density;
  setTheme: (theme: ThemeChoice) => void;
  setFont: (font: FontChoice) => void;
  setDensity: (density: Density) => void;
};

/** UI state: appearance settings, remembered per browser. First run matches the operating system. */
export const useAppearance = create<AppearanceState>((set, get) => ({
  theme: stored<ThemeChoice>(themeKey, ['light', 'dark', 'system'], 'system'),
  font: stored<FontChoice>(fontKey, ['standard', 'hyperlegible'], 'standard'),
  density: stored<Density>(densityKey, ['comfortable', 'compact'], 'comfortable'),
  setTheme: (theme) => {
    localStorage.setItem(themeKey, theme);
    applyAppearance(theme, get().font);
    set({ theme });
  },
  setFont: (font) => {
    localStorage.setItem(fontKey, font);
    applyAppearance(get().theme, font);
    set({ font });
  },
  setDensity: (density) => {
    localStorage.setItem(densityKey, density);
    set({ density });
  },
}));

/** Keeps "system" in step with the OS while the app is open. */
export function watchSystemTheme() {
  window.matchMedia?.('(prefers-color-scheme: dark)').addEventListener('change', () => {
    const { theme, font } = useAppearance.getState();
    if (theme === 'system') applyAppearance(theme, font);
  });
}
