"use client";

import { useEffect, useRef, useState, useMemo, useCallback, ReactNode } from "react";
import { NavLink } from "@/components/NavLink";
import { usePathname } from "next/navigation";
import { useAuth } from "../contexts/AuthContext";
import { useSidebar, PageSectionItem } from "../contexts/SidebarContext";
import { CollapseState } from "../hooks/useSidebarState";
import { DefaultSectionIcon, BookOpenIcon, InformationCircleIcon, DocumentTextIcon, ShieldCheckIcon } from "../lib/sidebarIcons";
import { DASHBOARD_ITEM, NAV_GROUPS, EXPANDABLE_NAV_GROUPS, REGULAR_USER_ITEMS, NavItem } from "../lib/globalNavConfig";
import { deriveNavFlags, filterExpandableNavGroups, isNavGroupVisible } from "../lib/navVisibility";
import { useAdminMode } from "../hooks/useAdminMode";
import { useMediaQuery } from "../hooks/useMediaQuery";
import { DOCS_URL } from "@/lib/config";
import { hasOwnShell } from "@/lib/ownShellPages";
import { viewAsBarHeight } from "@/lib/viewAs";
import { useUnsavedPages } from "@/lib/unsavedChanges";
import { SetupGuideNavItem } from "@/components/setup/SetupGuideNavItem";

/** Amber dot on a sidebar entry whose settings page holds unsaved edits (lib/unsavedChanges). */
function UnsavedMarker({ className = "" }: { className?: string }) {
  return (
    <span className={`h-1.5 w-1.5 shrink-0 rounded-full bg-amber-500 ${className}`} title="Unsaved changes">
      <span className="sr-only">Unsaved changes</span>
    </span>
  );
}

// Sidebar pixel widths
export const SIDEBAR_PX: Record<CollapseState, number> = {
  full: 224,   // w-56
  icons: 56,   // w-14
  hidden: 0,
};

const sidebarWidthClass: Record<CollapseState, string> = {
  full: "w-56",
  icons: "w-14",
  hidden: "w-0",
};

export function GlobalSidebar({ children }: { children: ReactNode }) {
  const {
    collapseState, cycleCollapseState, setCollapseState,
    pageSections, pageSectionsTitle, pageSectionsMode,
    mobileDrawerOpen, setMobileDrawerOpen,
  } = useSidebar();

  const { isAuthenticated, user, hasGlobalScope, hasFleetScope } = useAuth();
  // With trailingSlash: true the canonical client-nav URL is /foo/ while a
  // hard load can still surface /foo — normalize to the slash-less form all
  // nav-config hrefs use, so exact matches (active item, auto-expand) hold
  // for both.
  const rawPathname = usePathname();
  const pathname = rawPathname.length > 1 ? rawPathname.replace(/\/+$/, "") : rawPathname;

  // Settings pages holding unsaved edits: marked on their entry, and on the group or category
  // around it while that is collapsed.
  const unsavedPages = useUnsavedPages();
  const hasUnsavedPage = (hrefs: readonly string[]) => hrefs.some((href) => unsavedPages.includes(href));

  // Track desktop breakpoint
  const isDesktop = useMediaQuery("(min-width: 768px)");

  // Global admin mode toggle — gates the (purple) Global Admin section, identical to a real GA.
  const { globalAdminMode } = useAdminMode();

  // --- Scroll-spy for page sections ---
  const [activeSectionId, setActiveSectionId] = useState("");
  const observerRef = useRef<IntersectionObserver | null>(null);
  const visibleSections = useRef<Set<string>>(new Set());

  useEffect(() => {
    if (pageSectionsMode !== "scroll-spy" || pageSections.length === 0) return;

    observerRef.current?.disconnect();
    visibleSections.current.clear();

    const observer = new IntersectionObserver(
      (entries) => {
        for (const entry of entries) {
          if (entry.isIntersecting) {
            visibleSections.current.add(entry.target.id);
          } else {
            visibleSections.current.delete(entry.target.id);
          }
        }
        for (const item of pageSections) {
          if (visibleSections.current.has(item.id)) {
            setActiveSectionId(item.id);
            break;
          }
        }
      },
      // The top 80 px are the navbar plus a margin; a view-as bar above the navbar adds its own height.
      { rootMargin: `-${80 + viewAsBarHeight()}px 0px -60% 0px`, threshold: 0 },
    );

    observerRef.current = observer;

    for (const item of pageSections) {
      const el = document.getElementById(item.id);
      if (el) observer.observe(el);
    }

    return () => observer.disconnect();
  }, [pageSections, pageSectionsMode]);

  // Route mode: the active section is a pure function of the pathname — derived at
  // render instead of synced into state. Scroll-spy and manual scrollTo keep using the
  // state; the route match wins whenever it resolves.
  const routeActiveSectionId = useMemo(() => {
    if (pageSectionsMode !== "route" || pageSections.length === 0) return null;
    // Match by href first (more precise), fall back to last segment matching id
    const hrefMatch = pageSections.find((item) => item.href && pathname === item.href);
    if (hrefMatch) return hrefMatch.id;
    const segment = pathname.split("/").pop() ?? "";
    return pageSections.find((item) => item.id === segment)?.id ?? null;
  }, [pathname, pageSections, pageSectionsMode]);
  const effectiveActiveSectionId = routeActiveSectionId ?? activeSectionId;

  const scrollTo = useCallback((id: string) => {
    const el = document.getElementById(id);
    if (el) {
      // 90 px keep the section clear of the navbar; a view-as bar above the navbar adds its own height.
      const y = el.getBoundingClientRect().top + window.scrollY - 90 - viewAsBarHeight();
      window.scrollTo({ top: y, behavior: "smooth" });
    }
    setActiveSectionId(id);
    setMobileDrawerOpen(false);
  }, [setMobileDrawerOpen]);

  // --- Grouped page sections (expandable) ---
  const hasGroups = pageSections.some((item) => item.group);

  // Group items by their group name (preserving order of first appearance)
  const groupedSections = useMemo(() => {
    if (!hasGroups) return null;
    const groups: { name: string; icon?: ReactNode; items: PageSectionItem[] }[] = [];
    const seen = new Map<string, number>();
    for (const item of pageSections) {
      const g = item.group ?? "";
      if (!seen.has(g)) {
        seen.set(g, groups.length);
        groups.push({ name: g, icon: item.groupIcon, items: [] });
      }
      groups[seen.get(g)!].items.push(item);
    }
    return groups;
  }, [pageSections, hasGroups]);

  // Track which groups are expanded — default: group containing active item
  const [expandedGroups, setExpandedGroups] = useState<Set<string>>(new Set());

  // Auto-expand the group of the active section — adjust-during-render (react.dev
  // "storing information from previous renders"): expands once when the active section
  // changes, while still letting the user collapse that group afterwards.
  const [prevActiveForGroups, setPrevActiveForGroups] = useState("");
  if (prevActiveForGroups !== effectiveActiveSectionId) {
    setPrevActiveForGroups(effectiveActiveSectionId);
    if (groupedSections && effectiveActiveSectionId) {
      const activeGroup = groupedSections.find((group) =>
        group.items.some((item) => item.id === effectiveActiveSectionId));
      if (activeGroup && !expandedGroups.has(activeGroup.name)) {
        setExpandedGroups(new Set(expandedGroups).add(activeGroup.name));
      }
    }
  }

  const toggleGroup = useCallback((groupName: string) => {
    setExpandedGroups((prev) => {
      const next = new Set(prev);
      if (next.has(groupName)) next.delete(groupName);
      else next.add(groupName);
      return next;
    });
  }, []);

  // Track which expandable nav group categories are collapsed (e.g. "Global Admin")
  const [collapsedCategories, setCollapsedCategories] = useState<Set<string>>(new Set());

  const toggleCategory = useCallback((categoryId: string) => {
    setCollapsedCategories((prev) => {
      const next = new Set(prev);
      if (next.has(categoryId)) next.delete(categoryId);
      else next.add(categoryId);
      return next;
    });
  }, []);

  // --- Visibility filtering ---
  // Pure logic in lib/navVisibility.ts (pinned by the roles × nav-config matrix test).
  const navFlags = useMemo(
    () => deriveNavFlags({ user, hasGlobalScope, hasFleetScope, globalAdminMode }),
    [user, hasGlobalScope, hasFleetScope, globalAdminMode],
  );

  const visibleExpandableGroups = useMemo(
    () => filterExpandableNavGroups(EXPANDABLE_NAV_GROUPS, navFlags),
    [navFlags],
  );

  // Auto-expand the group containing the current pathname — adjust-during-render on
  // (pathname, visibleExpandableGroups). The groups identity matters too: on a hard
  // load (deep link, F5, post-deploy chunk-recovery reload) the first renders happen
  // while MSAL is still resolving and the groups array is empty — without re-running
  // once auth lands, the active group would stay collapsed.
  const [prevAutoExpand, setPrevAutoExpand] = useState<{
    path: string;
    groups: typeof visibleExpandableGroups;
  } | null>(null);
  if (prevAutoExpand?.path !== pathname || prevAutoExpand?.groups !== visibleExpandableGroups) {
    setPrevAutoExpand({ path: pathname, groups: visibleExpandableGroups });
    outer: for (const group of visibleExpandableGroups) {
      for (const item of group.items) {
        if (item.items.some((sub) => pathname === sub.href || pathname.startsWith(sub.href + "/"))) {
          // Auto-expand the category if collapsed
          if (collapsedCategories.has(group.id)) {
            const next = new Set(collapsedCategories);
            next.delete(group.id);
            setCollapsedCategories(next);
          }
          if (!expandedGroups.has(item.id)) {
            setExpandedGroups(new Set(expandedGroups).add(item.id));
          }
          break outer;
        }
      }
    }
  }

  // Landing page and pages with their own shell (push receiver, e-mail links): never show sidebar
  if (pathname === "/" || hasOwnShell(pathname)) {
    return <>{children}</>;
  }

  // Not authenticated: no sidebar. Public pages (/about, /terms, /privacy,
  // /get-started) bring their own landing shell (LandingNavbar + SiteFooter).
  if (!isAuthenticated) {
    return <>{children}</>;
  }

  // Whether a top navbar is present (determines sidebar top offset)
  const hasNavbar = isAuthenticated;

  // --- Render helpers ---

  const renderIcon = (icon: ReactNode | undefined, sizeClass = "w-4 h-4") => {
    if (icon) return <span className={`shrink-0 inline-flex items-center ${sizeClass}`}>{icon}</span>;
    return <DefaultSectionIcon className={`shrink-0 ${sizeClass}`} />;
  };

  const isNavActive = (href: string) => {
    if (href === "/dashboard") return pathname === "/dashboard" || pathname === "/";
    if (href === "/") return pathname === "/";
    return pathname.startsWith(href);
  };

  // Shared item classes
  const itemClass = (active: boolean, isGlobal = false) => {
    if (active) {
      return isGlobal
        ? "bg-purple-50 text-purple-700 font-semibold dark:bg-purple-900/30 dark:text-purple-300"
        : "bg-green-50 text-green-700 font-semibold dark:bg-green-900/30 dark:text-green-300";
    }
    return isGlobal
      ? "text-purple-600 hover:bg-purple-50 hover:text-purple-800 dark:text-purple-400 dark:hover:bg-purple-900/20 dark:hover:text-purple-300"
      : "text-gray-600 hover:bg-gray-100 hover:text-gray-900 dark:text-gray-400 dark:hover:bg-gray-700 dark:hover:text-gray-200";
  };

  // Every nav link below is a NavLink: no viewport prefetch (the sidebar renders ~20 links on
  // every page, which would be ~60 payload requests per page load), the route payload is
  // requested on hover/focus/touch instead. See components/NavLink.tsx and
  // internal/docs/web/portal-navigation-prefetch.md.
  // --- Render a global nav link ---
  const renderGlobalItem = (item: NavItem, isGlobal = false) => {
    const active = isNavActive(item.href);
    const base = `flex items-center gap-2.5 rounded-md text-sm transition-colors ${itemClass(active, isGlobal)}`;

    if (collapseState === "icons") {
      return (
        <li key={item.id}>
          <NavLink
            href={item.href}
            onClick={() => setMobileDrawerOpen(false)}
            className={`${base} px-2 py-2 justify-center relative group`}
            title={item.label}
          >
            <span className="flex items-center justify-center w-full">
              {renderIcon(item.icon, "w-4.5 h-4.5")}
            </span>
            <span className="absolute left-full ml-2 px-2 py-1 rounded bg-gray-900 text-white text-xs whitespace-nowrap opacity-0 pointer-events-none group-hover:opacity-100 transition-opacity z-50 dark:bg-gray-700">
              {item.label}
            </span>
          </NavLink>
        </li>
      );
    }

    return (
      <li key={item.id}>
        <NavLink href={item.href} onClick={() => setMobileDrawerOpen(false)} className={`${base} px-3 py-1.5`}>
          {renderIcon(item.icon, "w-4 h-4")}
          <span className="truncate">{item.label}</span>
        </NavLink>
      </li>
    );
  };

  // --- Render a page section item ---
  const renderSectionItem = (item: PageSectionItem) => {
    const active = effectiveActiveSectionId === item.id;
    const base = `flex items-center gap-2.5 rounded-md text-sm transition-colors ${itemClass(active)}`;

    if (collapseState === "icons") {
      const inner = (
        <span className="flex items-center justify-center w-full">
          {renderIcon(item.icon, "w-4.5 h-4.5")}
        </span>
      );

      if (pageSectionsMode === "route" && item.href) {
        return (
          <li key={item.id}>
            <NavLink href={item.href} onClick={() => setMobileDrawerOpen(false)} className={`${base} px-2 py-2 justify-center relative group`} title={item.label}>
              {inner}
              <span className="absolute left-full ml-2 px-2 py-1 rounded bg-gray-900 text-white text-xs whitespace-nowrap opacity-0 pointer-events-none group-hover:opacity-100 transition-opacity z-50 dark:bg-gray-700">{item.label}</span>
            </NavLink>
          </li>
        );
      }

      return (
        <li key={item.id}>
          <button onClick={() => scrollTo(item.id)} className={`${base} w-full px-2 py-2 justify-center relative group`} title={item.label}>
            {inner}
            <span className="absolute left-full ml-2 px-2 py-1 rounded bg-gray-900 text-white text-xs whitespace-nowrap opacity-0 pointer-events-none group-hover:opacity-100 transition-opacity z-50 dark:bg-gray-700">{item.label}</span>
          </button>
        </li>
      );
    }

    // Full mode
    if (pageSectionsMode === "route" && item.href) {
      return (
        <li key={item.id}>
          <NavLink href={item.href} onClick={() => setMobileDrawerOpen(false)} className={`${base} px-3 py-1.5`}>
            {renderIcon(item.icon, "w-4 h-4")}
            <span className="truncate">{item.label}</span>
          </NavLink>
        </li>
      );
    }

    return (
      <li key={item.id}>
        <button onClick={() => scrollTo(item.id)} className={`${base} w-full text-left px-3 py-1.5`}>
          {renderIcon(item.icon, "w-4 h-4")}
          <span className="truncate">{item.label}</span>
        </button>
      </li>
    );
  };

  // --- Build the nav content (shared between desktop and mobile) ---
  const visibleGroups = NAV_GROUPS.filter((group) => isNavGroupVisible(group, navFlags));
  const hasPageSections = pageSections.length > 0;

  const { isRegularUser, showDashboard, showSetupGuide } = navFlags;

  const renderNavContent = (isMobile = false) => (
    <>
      {/* Global nav — only when authenticated */}
      {isAuthenticated && (
        <>
          {/* Dashboard — own-tenant session list; hidden for regular users AND delegated-only MSP admins */}
          {showDashboard && (
            <ul className="space-y-0.5">
              {renderGlobalItem(DASHBOARD_ITEM)}
              {showSetupGuide && (
                <SetupGuideNavItem iconsOnly={collapseState === "icons" && !isMobile} onNavigate={() => setMobileDrawerOpen(false)} />
              )}
            </ul>
          )}

          {/* Regular user: only show Progress Portal */}
          {isRegularUser && (
            <div className={`${collapseState === "full" || isMobile ? "mt-3" : "mt-1"}`}>
              <ul className="space-y-0.5">
                {REGULAR_USER_ITEMS.map((item) => renderGlobalItem(item))}
              </ul>
            </div>
          )}

          {/* Admin/Operator flat groups */}
          {!isRegularUser && visibleGroups.map((group) => (
            <div key={group.id} className={`${collapseState === "full" || isMobile ? "mt-4" : "mt-1"}`}>
              {(collapseState === "full" || isMobile) && (
                <p className={`text-[11px] font-semibold uppercase tracking-wider mb-1 px-3 ${
                  group.style === "global"
                    ? "text-purple-500 dark:text-purple-400"
                    : "text-gray-400 dark:text-gray-500"
                }`}>
                  {group.label}
                </p>
              )}
              {collapseState === "icons" && !isMobile && (
                <hr className="mx-2 my-1.5 border-gray-200 dark:border-gray-700" />
              )}
              <ul className="space-y-0.5">
                {group.items.map((item) => renderGlobalItem(item, group.style === "global"))}
              </ul>
            </div>
          ))}

          {/* Expandable groups (GitHub-style) — Configuration, Global Admin */}
          {!isRegularUser && visibleExpandableGroups.map((group) => {
            const isCategoryCollapsed = collapsedCategories.has(group.id);
            return (
            <div key={group.id} className={`${collapseState === "full" || isMobile ? "mt-4" : "mt-1"}`}>
              {/* Group label — clickable to collapse/expand the category */}
              {(collapseState === "full" || isMobile) && (
                <button
                  onClick={() => toggleCategory(group.id)}
                  className={`w-full flex items-center justify-between text-[11px] font-semibold uppercase tracking-wider mb-1 px-3 py-0.5 rounded-sm transition-colors hover:opacity-80 ${
                    group.style === "global"
                      ? "text-purple-500 dark:text-purple-400"
                      : "text-gray-400 dark:text-gray-500"
                  }`}
                >
                  <span className="flex items-center gap-1.5">
                    {group.label}
                    {isCategoryCollapsed && hasUnsavedPage(group.items.flatMap((item) => item.items.map((sub) => sub.href))) && <UnsavedMarker />}
                  </span>
                  <svg
                    className={`w-3 h-3 shrink-0 transition-transform duration-150 ${isCategoryCollapsed ? "" : "rotate-90"}`}
                    fill="none" viewBox="0 0 24 24" stroke="currentColor" strokeWidth={2}
                  >
                    <path strokeLinecap="round" strokeLinejoin="round" d="M9 5l7 7-7 7" />
                  </svg>
                </button>
              )}
              {collapseState === "icons" && !isMobile && (
                <hr className={`mx-2 my-1.5 ${
                  group.style === "global"
                    ? "border-purple-200 dark:border-purple-800"
                    : "border-gray-200 dark:border-gray-700"
                }`} />
              )}
              {!isCategoryCollapsed && (
              <ul className="space-y-0.5">
                {group.items.map((expandItem) => {
                  const isExpanded = expandedGroups.has(expandItem.id);
                  const itemHasActive = expandItem.items.some((sub) => pathname === sub.href || pathname.startsWith(sub.href + "/"));
                  const itemHasUnsaved = hasUnsavedPage(expandItem.items.map((sub) => sub.href));
                  const firstHref = expandItem.items[0]?.href ?? "#";
                  const isGlobalStyle = group.style === "global";

                  if (collapseState === "icons" && !isMobile) {
                    // Icons mode: show group icon as link
                    return (
                      <li key={expandItem.id}>
                        <NavLink
                          href={firstHref}
                          onClick={() => setMobileDrawerOpen(false)}
                          className={`flex items-center justify-center px-2 py-2 rounded-md text-sm transition-colors relative group ${
                            itemHasActive
                              ? isGlobalStyle
                                ? "bg-purple-50 text-purple-700 font-semibold dark:bg-purple-900/30 dark:text-purple-300"
                                : "bg-green-50 text-green-700 font-semibold dark:bg-green-900/30 dark:text-green-300"
                              : isGlobalStyle
                                ? "text-purple-600 hover:bg-purple-50 hover:text-purple-800 dark:text-purple-400 dark:hover:bg-purple-900/20"
                                : "text-gray-600 hover:bg-gray-100 hover:text-gray-900 dark:text-gray-400 dark:hover:bg-gray-700 dark:hover:text-gray-200"
                          }`}
                          title={expandItem.label}
                        >
                          <span className="shrink-0 inline-flex items-center justify-center w-4.5 h-4.5">{expandItem.icon}</span>
                          {itemHasUnsaved && <UnsavedMarker className="absolute top-1 right-1" />}
                          <span className="absolute left-full ml-2 px-2 py-1 rounded bg-gray-900 text-white text-xs whitespace-nowrap opacity-0 pointer-events-none group-hover:opacity-100 transition-opacity z-50 dark:bg-gray-700">
                            {expandItem.label}
                          </span>
                        </NavLink>
                      </li>
                    );
                  }

                  // Full mode: GitHub-style expandable item
                  return (
                    <li key={expandItem.id}>
                      <button
                        onClick={() => toggleGroup(expandItem.id)}
                        className={`w-full flex items-center gap-2.5 px-3 py-1.5 rounded-md text-sm transition-colors ${
                          itemHasActive
                            ? isGlobalStyle
                              ? "text-purple-700 font-semibold dark:text-purple-300"
                              : "text-green-700 font-semibold dark:text-green-300"
                            : isGlobalStyle
                              ? "text-purple-600 hover:bg-purple-50 hover:text-purple-800 dark:text-purple-400 dark:hover:bg-purple-900/20"
                              : "text-gray-600 hover:bg-gray-100 hover:text-gray-900 dark:text-gray-400 dark:hover:bg-gray-700 dark:hover:text-gray-200"
                        }`}
                      >
                        <span className="shrink-0 inline-flex items-center w-4 h-4">{expandItem.icon}</span>
                        <span className="truncate flex-1 text-left">{expandItem.label}</span>
                        {!isExpanded && itemHasUnsaved && <UnsavedMarker />}
                        <svg
                          className={`w-3.5 h-3.5 shrink-0 text-gray-400 transition-transform duration-150 ${isExpanded ? "rotate-90" : ""}`}
                          fill="none" viewBox="0 0 24 24" stroke="currentColor" strokeWidth={2}
                        >
                          <path strokeLinecap="round" strokeLinejoin="round" d="M9 5l7 7-7 7" />
                        </svg>
                      </button>
                      {isExpanded && (() => {
                        // Pick the longest sub.href that matches the current pathname so a
                        // shorter sibling whose href is a strict prefix of the active route
                        // doesn't also light up. Example: with /admin/ops (Maintenance) and
                        // /admin/ops/session-cleanup, navigating to the latter previously
                        // marked BOTH active. Computed once per render and applied per sub.
                        const winningSubHref = expandItem.items
                          .filter((s) => pathname === s.href || pathname.startsWith(s.href + "/"))
                          .reduce<string | null>(
                            (longest, s) => longest == null || s.href.length > longest.length ? s.href : longest,
                            null,
                          );
                        return (
                        <ul className="mt-0.5 space-y-px">
                          {expandItem.items.map((sub) => {
                            const subActive = sub.href === winningSubHref;
                            return (
                              <li key={sub.id}>
                                <NavLink
                                  href={sub.href}
                                  onClick={() => setMobileDrawerOpen(false)}
                                  className={`relative block pl-10 pr-3 py-1 rounded-md text-[13px] transition-colors ${
                                    subActive
                                      ? isGlobalStyle
                                        ? "bg-purple-50 text-purple-700 font-medium dark:bg-purple-900/30 dark:text-purple-300"
                                        : "bg-green-50 text-green-700 font-medium dark:bg-green-900/30 dark:text-green-300"
                                      : "text-gray-500 hover:bg-gray-100 hover:text-gray-900 dark:text-gray-400 dark:hover:bg-gray-700 dark:hover:text-gray-200"
                                  }`}
                                >
                                  {sub.label}
                                  {unsavedPages.includes(sub.href) && (
                                    <UnsavedMarker className="absolute right-3 top-1/2 -translate-y-1/2" />
                                  )}
                                </NavLink>
                              </li>
                            );
                          })}
                        </ul>
                        );
                      })()}
                    </li>
                  );
                })}
              </ul>
              )}
            </div>
            );
          })}
        </>
      )}

      {/* Public (unauthenticated): show public nav items */}
      {!isAuthenticated && (
        <>
          <ul className="space-y-0.5">
            {renderGlobalItem({ id: "home", label: "Home", href: "/", icon: DASHBOARD_ITEM.icon })}
          </ul>
          <div className={`${collapseState === "full" || isMobile ? "mt-3" : "mt-1"}`}>
            <ul className="space-y-0.5">
              {renderGlobalItem({ id: "docs", label: "Docs", href: DOCS_URL, icon: <BookOpenIcon /> })}
              {renderGlobalItem({ id: "about", label: "About", href: "/about", icon: <InformationCircleIcon /> })}
              {renderGlobalItem({ id: "terms", label: "Terms", href: "/terms", icon: <DocumentTextIcon /> })}
              {renderGlobalItem({ id: "privacy", label: "Privacy", href: "/privacy", icon: <ShieldCheckIcon /> })}
            </ul>
          </div>
        </>
      )}

      {/* Divider (only when both global nav and page sections exist) + page sections */}
      {hasPageSections && (
        <>
          {/* Divider / spacing between nav and page sections */}
          {collapseState === "icons" && !isMobile ? (
            <hr className="mx-2 my-2 border-green-200 dark:border-green-800" />
          ) : (
            <div className="mt-4 mb-2 mx-3">
              <hr className="border-gray-200 dark:border-gray-700" />
            </div>
          )}
          {/* Title only for ungrouped sections (grouped sections have their own headers) */}
          {!groupedSections && (collapseState === "full" || isMobile) && (
            <p className="text-[11px] font-semibold uppercase tracking-wider mb-1 px-3 text-green-600 dark:text-green-400">
              {pageSectionsTitle}
            </p>
          )}

          {/* Grouped sections with expand/collapse (GitHub-style) */}
          {groupedSections ? (
            <ul className="space-y-0.5">
            {groupedSections.map((group) => {
              const isExpanded = expandedGroups.has(group.name);
              const groupHasActive = group.items.some((item) => item.id === effectiveActiveSectionId);
              const firstHref = group.items[0]?.href;

              if (collapseState === "icons" && !isMobile) {
                // In icons mode: show group icon as a link to the first item
                return (
                  <li key={group.name}>
                    <NavLink
                      href={firstHref ?? "#"}
                      onClick={() => setMobileDrawerOpen(false)}
                      className={`flex items-center justify-center px-2 py-2 rounded-md text-sm transition-colors relative group ${
                        groupHasActive
                          ? "bg-green-50 text-green-700 font-semibold dark:bg-green-900/30 dark:text-green-300"
                          : "text-gray-600 hover:bg-gray-100 hover:text-gray-900 dark:text-gray-400 dark:hover:bg-gray-700 dark:hover:text-gray-200"
                      }`}
                      title={group.name}
                    >
                      <span className="shrink-0 inline-flex items-center justify-center w-4.5 h-4.5">
                        {group.icon ? group.icon : renderIcon(undefined, "w-4.5 h-4.5")}
                      </span>
                      <span className="absolute left-full ml-2 px-2 py-1 rounded bg-gray-900 text-white text-xs whitespace-nowrap opacity-0 pointer-events-none group-hover:opacity-100 transition-opacity z-50 dark:bg-gray-700">
                        {group.name}
                      </span>
                    </NavLink>
                  </li>
                );
              }

              // Full mode: GitHub-style with icon + label + chevron
              return (
                <li key={group.name} className="mt-0.5">
                  <button
                    onClick={() => toggleGroup(group.name)}
                    className={`w-full flex items-center gap-2.5 px-3 py-1.5 rounded-md text-sm transition-colors ${
                      groupHasActive
                        ? "text-green-700 font-semibold dark:text-green-300"
                        : "text-gray-600 hover:bg-gray-100 hover:text-gray-900 dark:text-gray-400 dark:hover:bg-gray-700 dark:hover:text-gray-200"
                    }`}
                  >
                    {/* Group icon */}
                    <span className="shrink-0 inline-flex items-center w-4 h-4">
                      {group.icon ? group.icon : renderIcon(undefined, "w-4 h-4")}
                    </span>
                    {/* Group label */}
                    <span className="truncate flex-1 text-left">{group.name}</span>
                    {/* Chevron */}
                    <svg
                      className={`w-3.5 h-3.5 shrink-0 text-gray-400 transition-transform duration-150 ${isExpanded ? "rotate-90" : ""}`}
                      fill="none"
                      viewBox="0 0 24 24"
                      stroke="currentColor"
                      strokeWidth={2}
                    >
                      <path strokeLinecap="round" strokeLinejoin="round" d="M9 5l7 7-7 7" />
                    </svg>
                  </button>
                  {/* Sub-items — smaller, indented, no icons (GitHub-style) */}
                  {isExpanded && (
                    <ul className="mt-0.5 space-y-px">
                      {group.items.map((item) => {
                        const active = activeSectionId === item.id;
                        if (pageSectionsMode === "route" && item.href) {
                          return (
                            <li key={item.id}>
                              <NavLink
                                href={item.href}
                                onClick={() => setMobileDrawerOpen(false)}
                                className={`block pl-10 pr-3 py-1 rounded-md text-[13px] transition-colors ${
                                  active
                                    ? "bg-green-50 text-green-700 font-medium dark:bg-green-900/30 dark:text-green-300"
                                    : "text-gray-500 hover:bg-gray-100 hover:text-gray-900 dark:text-gray-400 dark:hover:bg-gray-700 dark:hover:text-gray-200"
                                }`}
                              >
                                {item.label}
                              </NavLink>
                            </li>
                          );
                        }
                        return (
                          <li key={item.id}>
                            <button
                              onClick={() => scrollTo(item.id)}
                              className={`w-full text-left block pl-10 pr-3 py-1 rounded-md text-[13px] transition-colors ${
                                active
                                  ? "bg-green-50 text-green-700 font-medium dark:bg-green-900/30 dark:text-green-300"
                                  : "text-gray-500 hover:bg-gray-100 hover:text-gray-900 dark:text-gray-400 dark:hover:bg-gray-700 dark:hover:text-gray-200"
                              }`}
                            >
                              {item.label}
                            </button>
                          </li>
                        );
                      })}
                    </ul>
                  )}
                </li>
              );
            })}
            </ul>
          ) : (
            /* Flat (ungrouped) sections — existing behavior */
            <ul className="space-y-0.5">
              {pageSections.map(renderSectionItem)}
            </ul>
          )}
        </>
      )}
    </>
  );

  return (
    <>
      {/* ===== Mobile: overlay ===== */}
      {mobileDrawerOpen && (
        <div
          className="fixed inset-0 z-40 bg-black/40 md:hidden"
          onClick={() => setMobileDrawerOpen(false)}
        />
      )}

      {/* ===== Mobile: drawer ===== */}
      <div
        className={`fixed top-0 left-0 z-50 h-full w-56 bg-white shadow-xl transition-transform duration-200 md:hidden dark:bg-gray-800 ${
          mobileDrawerOpen ? "translate-x-0" : "-translate-x-full"
        }`}
      >
        <div className="flex items-center justify-between px-4 pt-5 pb-3 border-b border-gray-100 dark:border-gray-700">
          <p className="text-xs font-semibold text-gray-400 uppercase tracking-wider dark:text-gray-500">
            Navigation
          </p>
          <button
            onClick={() => setMobileDrawerOpen(false)}
            className="p-1 rounded-md text-gray-400 hover:text-gray-600 hover:bg-gray-100 dark:hover:text-gray-300 dark:hover:bg-gray-700"
          >
            <svg className="w-4 h-4" fill="none" viewBox="0 0 24 24" stroke="currentColor" strokeWidth={2}>
              <path strokeLinecap="round" strokeLinejoin="round" d="M6 18L18 6M6 6l12 12" />
            </svg>
          </button>
        </div>
        <div className="p-3 overflow-y-auto max-h-[calc(100%-4rem)]" style={{ scrollbarWidth: "none" }}>
          {renderNavContent(true)}
        </div>
      </div>

      {/* ===== Mobile: chevron toggle (fixed, left edge, vertically centered) ===== */}
      <button
        onClick={() => setMobileDrawerOpen(true)}
        className="md:hidden fixed left-0 top-1/2 -translate-y-1/2 z-30 flex items-center justify-center w-5 h-16 rounded-r-lg bg-gray-200/90 text-gray-500 shadow-sm border border-l-0 border-gray-300 active:bg-gray-300 transition-colors dark:bg-gray-600/90 dark:text-gray-400 dark:border-gray-500 dark:active:bg-gray-500"
        aria-label="Open navigation"
      >
        <svg className="w-3 h-3" fill="none" viewBox="0 0 24 24" stroke="currentColor" strokeWidth={3}>
          <path strokeLinecap="round" strokeLinejoin="round" d="M9 5l7 7-7 7" />
        </svg>
      </button>

      {/* ===== Desktop: fixed sidebar ===== */}
      <aside
        className={`hidden md:flex fixed left-0 ${hasNavbar ? "top-[calc(3.5rem+var(--view-as-offset))]" : "top-[var(--view-as-offset)]"} bottom-0 z-20 flex-col transition-all duration-200 ease-in-out overflow-hidden ${sidebarWidthClass[collapseState]}`}
      >
        {collapseState !== "hidden" && (
          <nav className="flex flex-col h-full bg-white border-r border-gray-200 dark:bg-gray-800 dark:border-gray-700">
            <div className={`flex-1 overflow-y-auto overscroll-contain ${
              collapseState === "full" ? "p-3" : "p-1.5"
            }`} style={{ scrollbarWidth: "none" }}>
              {renderNavContent()}
            </div>
          </nav>
        )}
      </aside>

      {/* ===== Desktop: chevron toggle ===== */}
      <button
        onClick={collapseState === "hidden" ? () => setCollapseState("full") : cycleCollapseState}
        className={`hidden md:flex fixed z-30 top-1/2 -translate-y-1/2 items-center justify-center h-16 rounded-r-lg bg-gray-100 text-gray-400 shadow-sm border border-l-0 border-gray-200 transition-all duration-200 hover:bg-gray-200 hover:text-gray-600 dark:bg-gray-700 dark:text-gray-500 dark:border-gray-600 dark:hover:bg-gray-600 dark:hover:text-gray-300 ${
          collapseState === "hidden" ? "w-5" : "w-3.5"
        }`}
        style={{ left: SIDEBAR_PX[collapseState] }}
        aria-label={collapseState === "hidden" ? "Show sidebar" : "Collapse sidebar"}
        title={
          collapseState === "full"
            ? "Show icons only"
            : collapseState === "icons"
              ? "Hide sidebar"
              : "Show sidebar"
        }
      >
        <svg
          className={`w-2.5 h-2.5 transition-transform duration-200 ${collapseState === "hidden" ? "" : "rotate-180"}`}
          fill="none"
          viewBox="0 0 24 24"
          stroke="currentColor"
          strokeWidth={2.5}
        >
          <path strokeLinecap="round" strokeLinejoin="round" d="M9 5l7 7-7 7" />
        </svg>
      </button>

      {/* ===== Content — pushed right by sidebar width ===== */}
      <div
        style={{
          marginLeft: isDesktop ? SIDEBAR_PX[collapseState] : 0,
          transition: "margin-left 200ms ease-in-out",
        }}
      >
        {children}
      </div>
    </>
  );
}
