# Agent Plugin execution

Streaik hosts Agent Plugins 1.0.0 packages through the same tool contract as MCP and skills. In an agent file, place a descriptor in the `tools` array:

```json
{
  "type": "plugins",
  "execution": "server",
  "plugins": [
    { "type": "base64", "media_type": "application/zip", "data": "<existing base64 ZIP>" }
  ]
}
```

- Agent `execution: "client"` (or omitted) runs the package in the agent runtime. `"server"` sends a named hosted descriptor to the gateway on the agent's Responses transport. The gateway receives the package array, not the agent's execution field. Top-level `mcpServers`, `skills`, and `plugins` are not supported by the agent backend.
- For gateway `/v1/responses`, use `type: "plugins"` and `name: "plugins"`. For `/api/chat`, use `name: "plugins"` and `inputSchema: { "type": "object", "plugins": { "plugins": [...] } }`. Messages and Chat Completions use the same options in their native schema envelope.
- The host reads the package in memory, validates root `plugin.json`, and discovers immediate `skills/*/SKILL.md` entries and remote Streamable HTTP entries in root `mcp.json`. It does not extract archives, execute files, or launch stdio commands. Legacy HTTP+SSE is not supported on the hosted runtime. One unsupported MCP entry or a failed connection does not disable valid skills.
- MCP requests use the current host's endpoint authorization, scoped headers, and approval controls. The gateway does not acquire MCP credentials or copy request-level inference credentials to MCP. Package metadata is not a credential store. Agent-side Entra hosts may configure exact HTTPS endpoints with delegated `Scopes` in `StreaikAgents:McpEndpoints` (each entry has `Url` and `Scopes`). These tokens stay in the agent runtime and are not placed in the gateway request.
- In the web client, **Agents → Import agent** converts the AIHappey fields on file import. **Settings → Plugins → Execution** defaults to **Client**. **Hosted** uses the gateway for normal gateway chat only; direct-provider chat keeps browser execution. The **Context → Tools** viewer shows the hosted descriptor and safe metadata, without archive contents.
