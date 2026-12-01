/**
 * Development only: names the backend a local `next dev` talks to, which `scripts/dev-server.mjs` passes in as
 * NEXT_PUBLIC_DEV_BACKEND. The local Azurite setup and a local web on the production API (whose writes change live
 * data) look identical otherwise. A production build renders nothing: NODE_ENV is fixed at build time.
 */
export function DevBackendBadge() {
  if (process.env.NODE_ENV !== "development") return null;

  switch (process.env.NEXT_PUBLIC_DEV_BACKEND) {
    case "local":
      return (
        <span
          className="ml-3 shrink-0 rounded-full bg-green-100 px-2 py-0.5 text-[11px] font-semibold text-green-800 dark:bg-green-900/40 dark:text-green-300"
          title="This web talks to the local backend on the Azurite emulator. Nothing here reaches production."
        >
          Local backend · Azurite
        </span>
      );
    case "production":
      return (
        <span
          className="ml-3 shrink-0 rounded-full bg-amber-100 px-2 py-0.5 text-[11px] font-semibold text-amber-800 dark:bg-amber-900/40 dark:text-amber-300"
          title="This local web talks to the production backend. Every change writes live data."
        >
          Production API
        </span>
      );
    default:
      return null;
  }
}
