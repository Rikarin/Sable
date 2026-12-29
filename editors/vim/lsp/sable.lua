-- The Sable language server for Neovim 0.11 and later: with this directory
-- on 'runtimepath', `vim.lsp.enable("sable")` starts `sable lsp` for every
-- Sable buffer. Override any field with `vim.lsp.config("sable", { ... })`.
---@type vim.lsp.Config
return {
  cmd = { "sable", "lsp" },
  filetypes = { "sable" },
  -- The nearest package or workspace manifest; else the repository.
  root_markers = { "workspace.sb", "package.sb", ".git" },
  -- What the server takes at start: both on by default. A change later is
  -- sent as the "sable" section of workspace/didChangeConfiguration.
  init_options = {
    inlayHints = { enable = true },
    lints = { enable = true },
    -- 'commands' below has what a references lens runs.
    references = true,
  },
  commands = {
    -- A references lens, run with `vim.lsp.codelens.run()`: its places, in
    -- the list `vim.lsp.buf.references()` shows them in.
    ["sable.showReferences"] = function(command, context)
      local client = vim.lsp.get_client_by_id(context.client_id)
      local locations = command.arguments[3]
      if not client or #locations == 0 then
        return
      end
      local items = vim.lsp.util.locations_to_items(locations, client.offset_encoding)
      vim.fn.setqflist({}, " ", { title = "References", items = items })
      vim.cmd("botright copen")
    end,
  },
  settings = {
    sable = {
      inlayHints = { enable = true },
      lints = { enable = true },
    },
  },
}
