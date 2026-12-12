-- #318 E1 (8 Dec 2026, Omar): a passive LuaLaTeX recorder. Loaded with
--   lualatex -jobname=doc '\directlua{dofile("recorder.lua")}\input{doc.tex}'
-- it changes nothing (every callback hands back what it got) and writes doc.e1trace.json at the end of the run:
--   files   every file TeX opened (start_file), in order
--   lines   every input line read (process_input_buffer): file, line number, length
--   paras   per paragraph: the input lines read since the previous one, its group, a hash of the hlist before line
--           breaking, a hash of the paragraph settings, a hash of the broken lines, and each line's own hash
--   pages   per shipped page: a hash of the box and the line hashes found in it
--   marks   wall-clock times at load, begindocument, end of preamble, each page, enddocument and stop_run
-- Hashes are md5 over a plain serialisation of the node lists (ids, subtypes, characters, fonts, dimensions, glue).

local E = { files = {}, lines = {}, paras = {}, pages = {}, marks = {}, linecounts = {} }
e1rec = E

local now = os.gettimeofday
local t0 = now()
local function mark(name) E.marks[#E.marks + 1] = { name, now() - t0 } end
mark("load")

local GLYPH, GLUE, KERN, PENALTY = node.id("glyph"), node.id("glue"), node.id("kern"), node.id("penalty")
local HLIST, VLIST, RULE, DISC = node.id("hlist"), node.id("vlist"), node.id("rule"), node.id("disc")
local MATH, WHATSIT, INS, ADJUST = node.id("math"), node.id("whatsit"), node.id("ins"), node.id("adjust")
local MARK, DIR, BOUNDARY, LOCALPAR = node.id("mark"), node.id("dir"), node.id("boundary"), node.id("local_par")
local getglue, getfield = node.getglue, node.getfield

local function num(x) return x == nil and "_" or (math.type(x) == "float" and string.format("%.17g", x) or tostring(x)) end

local ser
ser = function(head, out)
  for n in node.traverse(head) do
    local id = n.id
    out[#out + 1] = id .. ":" .. (n.subtype or 0)
    if id == GLYPH then
      out[#out + 1] = n.char .. "/" .. n.font .. "/" .. n.xoffset .. "/" .. n.yoffset .. "/" .. num(getfield(n, "expansion_factor"))
    elseif id == GLUE then
      local w, st, sh, sto, sho = getglue(n)
      out[#out + 1] = w .. "/" .. st .. "/" .. sh .. "/" .. sto .. "/" .. sho
      if n.leader then out[#out + 1] = "{"; ser(n.leader, out); out[#out + 1] = "}" end
    elseif id == KERN then
      out[#out + 1] = tostring(n.kern)
    elseif id == PENALTY then
      out[#out + 1] = tostring(n.penalty)
    elseif id == HLIST or id == VLIST then
      out[#out + 1] = n.width .. "/" .. n.height .. "/" .. n.depth .. "/" .. n.shift .. "/" .. num(n.glue_set) .. "/" .. n.glue_sign .. "/" .. n.glue_order
      out[#out + 1] = "{"; ser(n.head, out); out[#out + 1] = "}"
    elseif id == RULE then
      out[#out + 1] = num(n.width) .. "/" .. num(n.height) .. "/" .. num(n.depth)
    elseif id == DISC then
      out[#out + 1] = "pre{"; ser(n.pre, out); out[#out + 1] = "}post{"; ser(n.post, out)
      out[#out + 1] = "}rep{"; ser(n.replace, out); out[#out + 1] = "}" .. num(n.penalty)
    elseif id == MATH then
      out[#out + 1] = num(n.surround) .. "/" .. table.concat({ getglue(n) }, "/")
    elseif id == INS or id == ADJUST then
      out[#out + 1] = "{"; ser(n.head, out); out[#out + 1] = "}"
    elseif id == WHATSIT then
      -- Only the subtype (already written). Reading a whatsit's data is not passive: on hyperref's late_lua and
      -- literal nodes it turns the stored token list into a string, and the bookmarks then break in pass 2.
    elseif id == DIR then
      out[#out + 1] = tostring(n.dir)
    elseif id == BOUNDARY then
      out[#out + 1] = tostring(n.value)
    end
  end
end

local function hash(head)
  local out = {}
  ser(head, out)
  return md5.sumhexa(table.concat(out, ","))
end

-- tex[name] reads integer parameters. The penalty arrays are specifications: only tex.get(name) reads them, it gives
-- nil while an array is empty, and (careful) it hands back the name itself for a name it doesn't know.
local SPEC = { interlinepenalties = true, clubpenalties = true, widowpenalties = true, displaywidowpenalties = true }
local function param(k)
  local ok, v = pcall(function() if SPEC[k] then return tex.get(k) end return tex[k] end)
  if not ok then return nil end
  if SPEC[k] then
    if v == nil then return "" end            -- empty array
    if type(v) ~= "table" then return nil end -- not a specification after all
    return table.concat(v, ":")
  end
  return v
end

-- Everything TeX's line breaker reads besides the list itself.
local glues = { "leftskip", "rightskip", "parfillskip", "baselineskip", "lineskip" }
local ints = {
  "hsize", "hangindent", "hangafter", "tolerance", "pretolerance", "emergencystretch", "looseness", "linepenalty",
  "hyphenpenalty", "exhyphenpenalty", "adjdemerits", "doublehyphendemerits", "finalhyphendemerits", "interlinepenalty",
  "clubpenalty", "widowpenalty", "brokenpenalty", "lastlinefit", "adjustspacing", "protrudechars", "lineskiplimit",
  "pardir", "textdir", "uchyph", "lefthyphenmin", "righthyphenmin", "language",
}
local function settings()
  local out = {}
  for _, g in ipairs(glues) do out[#out + 1] = g .. "=" .. table.concat({ tex.getglue(g) }, "/") end
  for _, k in ipairs(ints) do out[#out + 1] = k .. "=" .. num(param(k)) end
  local ps = tex.parshape
  if type(ps) == "table" then
    local rows = {}
    for _, r in ipairs(ps) do rows[#rows + 1] = table.concat(r, ":") end
    out[#out + 1] = "parshape=" .. table.concat(rows, ";")
  else
    out[#out + 1] = "parshape=" .. num(ps)
  end
  return md5.sumhexa(table.concat(out, ","))
end


-- Every callback body runs under pcall (Zayd's trap 2): an error inside a callback must not change what TeX does.
-- Errors are counted and the first few kept in the trace, so a run that hid one shows it.
E.errors = { count = 0, first = {} }
local function safe(name, f, ret)
  return function(...)
    local ok, err = pcall(f, ...)
    if not ok then
      E.errors.count = E.errors.count + 1
      if #E.errors.first < 5 then E.errors.first[#E.errors.first + 1] = name .. ": " .. tostring(err) end
    end
    return ret(...)
  end
end
local function passthrough(x) return x end
local function keep() return true end
local function nothing() end

local lastLine = 0
local pending -- the paragraph between pre and post line breaking

luatexbase.add_to_callback("start_file", safe("start_file", function(category, name)
  E.files[#E.files + 1] = name
end, nothing), "e1rec.files")

-- Lines of the document's own files are kept one by one; files from the TeX tree (absolute paths) only as counts.
luatexbase.add_to_callback("process_input_buffer", safe("process_input_buffer", function(buffer)
  local file = status.filename or ""
  if file:sub(1, 1) == "/" then
    E.linecounts[file] = (E.linecounts[file] or 0) + 1
  else
    E.lines[#E.lines + 1] = { file, status.linenumber or 0, #buffer }
  end
end, passthrough), "e1rec.lines")

-- What the glue and penalties between the broken lines also depend on: the depth of the box above the paragraph on
-- the enclosing vertical list (baselineskip), the lines already set when a display interrupted it (prevgraf), and
-- the penalties around displays. Kept apart from settings so M4 can test the line content and the full result.
local ctxints = { "displaywidowpenalty", "predisplaypenalty", "postdisplaypenalty", "interlinepenalties",
  "clubpenalties", "widowpenalties", "displaywidowpenalties" }
local function context()
  local out = {}
  local ok, nest = pcall(function() return tex.nest end)
  if ok and nest then
    local ptr = nest.ptr
    local up = ptr and ptr > 0 and nest[ptr - 1]
    local here = ptr and nest[ptr]
    out[#out + 1] = "prevdepth=" .. num(up and up.prevdepth)
    out[#out + 1] = "prevgraf=" .. num(here and here.prevgraf)
  end
  for _, k in ipairs(ctxints) do out[#out + 1] = k .. "=" .. num(param(k)) end
  return md5.sumhexa(table.concat(out, ","))
end

-- Every key name must read as something: a typo would otherwise hash the same constant for every paragraph.
E.unreadable = {}
for _, k in ipairs(ints) do if param(k) == nil then E.unreadable[#E.unreadable + 1] = k end end
for _, k in ipairs(ctxints) do if param(k) == nil then E.unreadable[#E.unreadable + 1] = k end end

luatexbase.add_to_callback("pre_linebreak_filter", safe("pre_linebreak_filter", function(head, groupcode)
  pending = {
    from = lastLine + 1, to = #E.lines, group = groupcode or "",
    before = hash(head), settings = settings(), context = context(),
  }
  lastLine = #E.lines
end, keep), "e1rec.pre")

luatexbase.add_to_callback("post_linebreak_filter", safe("post_linebreak_filter", function(head, groupcode)
  local p = pending or { from = lastLine + 1, to = #E.lines, group = groupcode or "", before = "", settings = settings() }
  pending = nil
  p.after = hash(head)
  local lines = {}
  for n in node.traverse_id(HLIST, head) do lines[#lines + 1] = hash(n.head) end
  p.lines = lines
  p.t = now() - t0
  E.paras[#E.paras + 1] = p
end, keep), "e1rec.post")

local function page(box)
  local b = tex.getbox(box)
  local found = {}
  local function walk(h)
    for n in node.traverse(h) do
      if n.id == HLIST then
        if n.subtype == 1 then found[#found + 1] = hash(n.head) end
        walk(n.head)
      elseif n.id == VLIST then
        walk(n.head)
      end
    end
  end
  if b then walk(b.head) end
  E.pages[#E.pages + 1] = { box = b and hash(b.head) or "", lines = found, t = now() - t0 }
end

E.page = safe("page", page, nothing)
E.mark = safe("mark", mark, nothing)

local function json(v)
  local t = type(v)
  if t == "table" then
    if #v > 0 or next(v) == nil then
      local parts = {}
      for i = 1, #v do parts[i] = json(v[i]) end
      return "[" .. table.concat(parts, ",") .. "]"
    end
    local keys, parts = {}, {}
    for k, x in pairs(v) do if type(x) ~= "function" then keys[#keys + 1] = k end end
    table.sort(keys)
    for _, k in ipairs(keys) do parts[#parts + 1] = string.format("%q", k) .. ":" .. json(v[k]) end
    return "{" .. table.concat(parts, ",") .. "}"
  elseif t == "string" then
    return '"' .. v:gsub('[%c"\\]', function(c) return string.format("\\u%04x", c:byte()) end) .. '"'
  elseif t == "number" then
    return num(v)
  end
  return tostring(v)
end

luatexbase.add_to_callback("stop_run", function()
  pcall(mark, "stop_run")
  local f = io.open(tex.jobname .. ".e1trace.json", "w")
  if f then f:write(json(E)); f:close() end
end, "e1rec.stop")

-- LaTeX's hooks for the page boxes and the phase marks. They only call back into Lua.
tex.print("\\AddToHook{shipout/before}{\\directlua{e1rec.page(\\number\\ShipoutBox)}}"
  .. "\\AddToHook{begindocument/before}{\\directlua{e1rec.mark('begindocument')}}"
  .. "\\AddToHook{begindocument/end}{\\directlua{e1rec.mark('body')}}"
  .. "\\AddToHook{enddocument}{\\directlua{e1rec.mark('enddocument')}}"
  .. "\\AddToHook{enddocument/afterlastpage}{\\directlua{e1rec.mark('afterlastpage')}}")
