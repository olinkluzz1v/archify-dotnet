import assert from 'node:assert/strict';
import path from 'node:path';
import { test } from 'node:test';
import { loadConfig, extractFacts, buildGraph, evaluateGraph } from '../lib/analysis.mjs';
import { MODULE_ROOT } from './helpers.mjs';

const FIXTURE = path.join(MODULE_ROOT, 'test', 'fixtures', 'csharp-basic');
const PROJECT_FIXTURE = path.join(MODULE_ROOT, 'test', 'fixtures', 'csharp-projects');
const config = () => loadConfig();

function analyze() {
  const { facts } = extractFacts(FIXTURE, { language: 'csharp', config: config() });
  return facts;
}

test('csharp: compiler-resolved type references become edges with exact coordinates', () => {
  const facts = analyze();
  assert.equal(facts.repository.language, 'csharp');
  const edge = facts.imports.find((imp) => imp.from === 'src/App/Services/TimesheetService.cs' && imp.to === 'src/App/Data/Stores.cs'
    && imp.specifier === 'App.Data.TimesheetStore');
  assert.ok(edge, 'Services -> Data edge exists');
  assert.equal(edge.line, 3);
  assert.equal(edge.kind, 'static');
  assert.equal(edge.resolved, true);
});

test('csharp: a using-free comment or string mention never produces an edge', () => {
  const facts = analyze();
  // AuditLog.Write mentions App.Services.TimesheetService in a comment and a
  // string. The only Stores -> Services edge is the real one at line 3/4-5.
  const edges = facts.imports.filter((imp) => imp.resolved && imp.from === 'src/App/Data/Stores.cs' && imp.to === 'src/App/Services/TimesheetService.cs');
  assert.equal(edges.length, 1);
  assert.ok(edges[0].line < 8, 'edge comes from the real reference, not the mentions');
});

test('csharp: declared project references stay separate from resolved dependencies', () => {
  const facts = analyze();
  const app = facts.languageScope.projects.find((project) => project.id === 'src/App/App.csproj');
  assert.deepEqual(app.references, ['src/Core/Core.csproj']);
  // Services never uses Core: declaration alone manufactures no edge.
  assert.ok(!facts.imports.some((imp) => imp.from.startsWith('src/App/Services/') && imp.to === 'src/Core/Clock.cs'));
  assert.ok(!facts.imports.some((imp) => imp.from.startsWith('src/App/Data/') && imp.to === 'src/Core/Clock.cs'));
  // Web does use Core.Clock: that edge is real evidence.
  assert.ok(facts.imports.some((imp) => imp.from === 'src/App/Web/HomeController.cs' && imp.to === 'src/Core/Clock.cs' && imp.resolved));
  const nested = facts.imports.find((imp) => imp.to === 'src/Core/Clock.cs' && /Nested/.test(imp.specifier || ''));
  assert.equal(nested?.specifier, 'Core.Clock.Nested', 'nested source types keep their containing type in evidence');
});

test('csharp: unbound third-party types are visible unresolved evidence, never edges', () => {
  const facts = analyze();
  const external = facts.imports.filter((imp) => !imp.resolved && /Newtonsoft/.test(imp.specifier));
  assert.ok(external.length >= 1, 'Newtonsoft reference recorded as unresolved');
  const staticChain = facts.imports.filter((imp) => !imp.resolved && imp.specifier === 'Newtonsoft.Json.JsonConvert.SerializeObject');
  assert.equal(staticChain.length, 1, 'one static external member chain is one unresolved record');
  const fragments = facts.imports.filter((imp) => !imp.resolved && ['Json', 'JsonConvert', 'SerializeObject'].includes(imp.specifier));
  assert.deepEqual(fragments, [], 'member-chain fragments do not become duplicate unresolved records');
  assert.ok(facts.unresolved.external >= 1);
  assert.ok(!facts.imports.some((imp) => imp.resolved && /Newtonsoft/.test(imp.specifier || '')));
  const total = Object.values(facts.unresolved).reduce((sum, count) => sum + count, 0);
  assert.equal(total, facts.imports.filter((imp) => !imp.resolved).length, 'counters match unresolved entries');
});

test('csharp: function complexity and nesting measurements feed the shared rule', () => {
  const facts = analyze();
  const complex = facts.functions.find((fn) => fn.qualname === 'App.Web.HomeController.Complex');
  assert.ok(complex, 'measured');
  assert.equal(complex.complexity, 6);
  assert.equal(complex.nesting, 2);
  assert.ok(complex.sourceRange.sha256.length === 64);
  const local = facts.functions.find((fn) => fn.qualname === 'App.Web.MeasurementCases.Counter.get.<locals>.Local');
  assert.ok(local, 'local functions inside accessors are measured');
  assert.equal(local.complexity, 2);
  const expressionProperty = facts.functions.find((fn) => fn.qualname === 'App.Web.MeasurementCases.Expression.get');
  assert.ok(expressionProperty, 'expression-bodied properties measure as getters');
  assert.equal(expressionProperty.complexity, 2);
});

test('csharp: the module graph reports the known cycle as structural evidence with exact membership', () => {
  const facts = analyze();
  const graph = buildGraph(facts, config());
  const findings = evaluateGraph(graph, config(), facts);
  const cycle = findings.diagnostics.find((diagnostic) => diagnostic.code === 'coupling/cycle');
  assert.ok(cycle, 'module coupling cycle reported');
  assert.equal(cycle.severity, 'error');
  assert.equal(cycle.evidence.kind, 'structural');
  assert.match(cycle.message, /structural C# dependency cycle/);
  assert.doesNotMatch(cycle.message, /module-scope|deferred|conditional|type-only/);
  const subjects = JSON.stringify(cycle.subjects || cycle);
  assert.ok(subjects.includes('src-app-data') && subjects.includes('src-app-services'), 'cycle membership is exactly Services and Data');
  assert.ok(!subjects.includes('src-app-web'), 'Web is not part of the cycle');
  const fileCycle = findings.diagnostics.find((diagnostic) => diagnostic.code === 'coupling/import-cycle');
  assert.ok(fileCycle, 'file dependency cycle reported');
  assert.equal(fileCycle.severity, 'warning');
  assert.equal(fileCycle.evidence.kind, 'structural');
  assert.match(fileCycle.message, /C# files form a structural dependency cycle/);
  assert.doesNotMatch(fileCycle.message, /module-scope import|partially initialized|deferred or conditional/);
});

test('csharp: root projects group cleanly and unsupported project references stay visible', () => {
  const { facts } = extractFacts(PROJECT_FIXTURE, { language: 'csharp', config: config() });
  const root = facts.languageScope.projects.find((project) => project.id === 'Root.csproj');
  assert.deepEqual(root.references, [], 'conditional project references are not followed without MSBuild evaluation');
  assert.deepEqual(facts.languageScope.declaredReferencesOutsideScope, [
    { project: 'Root.csproj', reference: '../../Outside/Outside.csproj' },
  ], 'escaping literal references stay visible; wildcard and expansion references are not treated as literal paths');
  assert.ok(!facts.imports.some((imp) => imp.resolved && imp.to === 'Sub/SubType.cs'), 'conditional references manufacture no binding');
  const graph = buildGraph(facts, config());
  const feature = graph.modules.find((module) => module.files === 1 && module.entry.includes('Feature/UsesSub.cs'));
  assert.equal(feature.path, 'Feature', 'root project feature paths do not gain a leading slash');
  const rootFile = graph.modules.find((module) => module.entry.includes('RootFile.cs'));
  assert.equal(rootFile.path, '', "files at a root project root stay in the root module");
});

test('csharp: missing SDK fails with an actionable diagnostic', () => {
  const original = process.env.ARCHIFY_DOTNET;
  process.env.ARCHIFY_DOTNET = 'definitely-not-a-dotnet-executable';
  try {
    assert.throws(() => analyze(), (error) => JSON.stringify(error.diagnostics || error.message).includes('csharp-unavailable'));
  } finally {
    if (original === undefined) delete process.env.ARCHIFY_DOTNET;
    else process.env.ARCHIFY_DOTNET = original;
  }
});
