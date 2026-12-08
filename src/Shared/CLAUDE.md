# Shared

`AutopilotMonitor.Shared` and `AutopilotMonitor.DecisionCore` define the wire contract. The net48 agent consumes them through netstandard2.0; backend, web and MCP consume them through generated types. These rules apply on top of the repository CLAUDE.md.

- Every API response is a typed DTO with its parity fact, request bodies implement `IApiRequest`, and every non-2xx body is the `IApiErrorResponse` envelope (`Models/CommonApiModels.cs`).
- Any change to a wire model under `AutopilotMonitor.Shared/Models`, even an XML `<summary>` on a property, changes `shared-manifests.json` and the generated TypeScript of web and MCP. Regenerate before committing, otherwise CI fails: `AM_WRITE_SHARED_MANIFESTS=1 dotnet test --filter SharedManifestParityTests`, then `node scripts/generate-shared-manifest-types.js` in the web folder, and stage the generated files that changed. MCP vocabularies come from this generation; never retype them.
- A new event type in `Constants.EventTypes` also goes into a group of `EVENT_TYPES_CATALOG` in the MCP server (`src/McpServer/autopilot-monitor-mcp/src/resource-catalog.ts`); its drift test fails otherwise.

Maintainer rules (private submodule): @../../internal/claude/shared.md
