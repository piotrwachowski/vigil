import { Link, Outlet, useRouterState } from '@tanstack/react-router';
import { BotIcon, BrainIcon, ChevronsUpDownIcon, InboxIcon, ListChecksIcon, MonitorIcon, MoonIcon, ShieldIcon, SunIcon, TypeIcon } from 'lucide-react';
import { Fragment, type ReactNode } from 'react';
import { Avatar, AvatarFallback } from '@/components/ui/avatar';
import { Breadcrumb, BreadcrumbItem, BreadcrumbLink, BreadcrumbList, BreadcrumbPage, BreadcrumbSeparator } from '@/components/ui/breadcrumb';
import {
  DropdownMenu,
  DropdownMenuCheckboxItem,
  DropdownMenuContent,
  DropdownMenuGroup,
  DropdownMenuLabel,
  DropdownMenuRadioGroup,
  DropdownMenuRadioItem,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from '@/components/ui/dropdown-menu';
import { Separator } from '@/components/ui/separator';
import {
  Sidebar,
  SidebarContent,
  SidebarFooter,
  SidebarGroup,
  SidebarGroupLabel,
  SidebarHeader,
  SidebarInset,
  SidebarMenu,
  SidebarMenuBadge,
  SidebarMenuButton,
  SidebarMenuItem,
  SidebarProvider,
  SidebarTrigger,
  useSidebar,
} from '@/components/ui/sidebar';
import { type ThemeChoice, useAppearance } from './theme';

/**
 * The frame around every page: shadcn's sidebar-08 "inset" layout. A sidebar with the app, navigation and the signed-in
 * user; the page in a rounded panel with a header (sidebar toggle and breadcrumbs).
 */
export function AppShell({ waiting = 0, children }: { waiting?: number; children?: ReactNode }) {
  return (
    <SidebarProvider>
      <AppSidebar waiting={waiting} />
      <SidebarInset className="h-svh overflow-hidden md:h-[calc(100svh-1rem)]">
        <header className="flex h-14 shrink-0 items-center gap-2 border-b">
          <div className="flex min-w-0 items-center gap-2 px-4">
            <SidebarTrigger className="-ml-1" />
            <Separator orientation="vertical" className="mr-2 data-vertical:h-4 data-vertical:self-auto" />
            <Crumbs />
          </div>
        </header>
        <div className="min-h-0 flex-1">{children ?? <Outlet />}</div>
      </SidebarInset>
    </SidebarProvider>
  );
}

const nav = [
  { to: '/', label: 'Investigations', icon: ListChecksIcon },
  { to: '/approvals', label: 'Waiting for you', icon: InboxIcon },
  { to: '/agents', label: 'Agents', icon: BotIcon },
  { to: '/memory', label: 'Memory', icon: BrainIcon },
] as const;

function AppSidebar({ waiting }: { waiting: number }) {
  const pathname = useRouterState({ select: (s) => s.location.pathname });
  const active = (to: string) => (to === '/' ? pathname === '/' || pathname.startsWith('/investigations') : pathname.startsWith(to));

  return (
    <Sidebar variant="inset">
      <SidebarHeader>
        <SidebarMenu>
          <SidebarMenuItem>
            <SidebarMenuButton size="lg" render={<Link to="/" />}>
              <div className="flex aspect-square size-8 items-center justify-center rounded-lg bg-sidebar-primary text-sidebar-primary-foreground">
                <ShieldIcon className="size-4" />
              </div>
              <div className="grid flex-1 text-left text-sm leading-tight">
                <span className="truncate font-medium">Vigil</span>
                <span className="truncate text-xs">SOC investigations</span>
              </div>
            </SidebarMenuButton>
          </SidebarMenuItem>
        </SidebarMenu>
      </SidebarHeader>
      <SidebarContent>
        <SidebarGroup>
          <SidebarGroupLabel>Platform</SidebarGroupLabel>
          <SidebarMenu>
            {nav.map((item) => (
              <SidebarMenuItem key={item.to}>
                <SidebarMenuButton isActive={active(item.to)} tooltip={item.label} render={<Link to={item.to} />}>
                  <item.icon />
                  <span>{item.label}</span>
                </SidebarMenuButton>
                {item.to === '/approvals' && waiting > 0 && (
                  <SidebarMenuBadge className="bg-attention-tint text-attention" aria-label={`${waiting} waiting`}>
                    {waiting}
                  </SidebarMenuBadge>
                )}
              </SidebarMenuItem>
            ))}
          </SidebarMenu>
        </SidebarGroup>
      </SidebarContent>
      <SidebarFooter>
        <NavUser />
      </SidebarFooter>
    </Sidebar>
  );
}

const themes: { value: ThemeChoice; label: string; icon: typeof SunIcon }[] = [
  { value: 'light', label: 'Light', icon: SunIcon },
  { value: 'dark', label: 'Dark', icon: MoonIcon },
  { value: 'system', label: 'Match system', icon: MonitorIcon },
];

/** The signed-in user (the development identity) and the appearance settings. */
function NavUser() {
  const { isMobile } = useSidebar();
  const { theme, font, setTheme, setFont } = useAppearance();
  return (
    <SidebarMenu>
      <SidebarMenuItem>
        <DropdownMenu>
          <DropdownMenuTrigger render={<SidebarMenuButton size="lg" className="aria-expanded:bg-muted" />}>
            <Avatar>
              <AvatarFallback>DA</AvatarFallback>
            </Avatar>
            <div className="grid flex-1 text-left text-sm leading-tight">
              <span className="truncate font-medium">Development analyst</span>
              <span className="truncate text-xs">dev-analyst@vigil.local</span>
            </div>
            <ChevronsUpDownIcon className="ml-auto size-4" />
          </DropdownMenuTrigger>
          <DropdownMenuContent className="min-w-56 rounded-lg" side={isMobile ? 'bottom' : 'right'} align="end" sideOffset={4}>
            <DropdownMenuGroup>
              <DropdownMenuLabel className="text-xs text-muted-foreground">Signed in with the development identity</DropdownMenuLabel>
            </DropdownMenuGroup>
            <DropdownMenuSeparator />
            <DropdownMenuGroup>
              <DropdownMenuLabel className="text-xs text-muted-foreground">Theme</DropdownMenuLabel>
              <DropdownMenuRadioGroup value={theme} onValueChange={(value) => setTheme(value as ThemeChoice)}>
                {themes.map((t) => (
                  <DropdownMenuRadioItem key={t.value} value={t.value}>
                    <t.icon />
                    {t.label}
                  </DropdownMenuRadioItem>
                ))}
              </DropdownMenuRadioGroup>
            </DropdownMenuGroup>
            <DropdownMenuSeparator />
            <DropdownMenuGroup>
              <DropdownMenuCheckboxItem checked={font === 'hyperlegible'} onCheckedChange={(checked) => setFont(checked ? 'hyperlegible' : 'standard')}>
                <TypeIcon />
                Hyperlegible font
              </DropdownMenuCheckboxItem>
            </DropdownMenuGroup>
          </DropdownMenuContent>
        </DropdownMenu>
      </SidebarMenuItem>
    </SidebarMenu>
  );
}

/** Where the analyst is: the section, then the investigation or the recorded run. */
function Crumbs() {
  const pathname = useRouterState({ select: (s) => s.location.pathname });
  const parts: { label: string; to?: '/' | '/preview' }[] = pathname.startsWith('/investigations/')
    ? [
        { label: 'Investigations', to: '/' },
        { label: decodeURIComponent(pathname.split('/')[2] ?? '') },
        ...(pathname.endsWith('/replay') ? [{ label: 'Replay' }] : []),
      ]
    : pathname.startsWith('/approvals')
      ? [{ label: 'Waiting for you' }]
      : pathname.startsWith('/agents')
        ? [{ label: 'Agents' }]
        : pathname.startsWith('/memory')
          ? [{ label: 'Memory' }]
        : pathname.startsWith('/preview/')
          ? [{ label: 'Preview', to: '/preview' }, { label: decodeURIComponent(pathname.split('/')[2] ?? '') }]
          : pathname.startsWith('/preview')
            ? [{ label: 'Preview' }]
            : [{ label: 'Investigations' }];

  return (
    <Breadcrumb className="min-w-0">
      <BreadcrumbList className="flex-nowrap">
        {parts.map((part, i) => (
          <Fragment key={part.label}>
            {i > 0 && <BreadcrumbSeparator className="hidden md:block" />}
            <BreadcrumbItem className={i < parts.length - 1 ? 'hidden md:block' : 'min-w-0'}>
              {part.to ? (
                <BreadcrumbLink render={<Link to={part.to} />}>{part.label}</BreadcrumbLink>
              ) : (
                <BreadcrumbPage className="truncate">{part.label}</BreadcrumbPage>
              )}
            </BreadcrumbItem>
          </Fragment>
        ))}
      </BreadcrumbList>
    </Breadcrumb>
  );
}

