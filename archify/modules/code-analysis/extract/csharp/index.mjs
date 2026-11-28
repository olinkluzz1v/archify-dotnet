import fs from 'node:fs';
import path from 'node:path';
import { createHash } from 'node:crypto';
import { listFiles, snapshotTree, classifyRole, lineCount } from '../shared/files.mjs';
import { matcher } from '../shared/glob.mjs';
import { describeRepository } from '../shared/git.mjs';
import { fail } from '../shared/diagnostics.mjs';
import { parseProject, resolveReference, assignFiles } from './projects.mjs';
import { ensureHelper, runHelper } from './helper.mjs';
import { rangeText } from '../shared/source-range.mjs';

export const id = 'csharp';
export const REVISION = 1;
const DEFAULT_INCLUDE = JSON.parse(fs.readFileSync(new URL('../../config/defaults.json', import.meta.url), 'utf8')).include;
const CSHARP_INCLUDE = ['**/*.cs'];

function usesDefaultInclude(include) {
  if (include?.length !== DEFAULT_INCLUDE.length) return false;
  return DEFAULT_INCLUDE.every((glob, index) => glob === include[index]);
}

function csharpInclude(include) {
  // Keep the shared defaults stable for existing comparison receipts.
  return usesDefaultInclude(include) ? CSHARP_INCLUDE : include;
}

export const detect = (root, config) => listFiles(root, { ...config, include: csharpInclude(config.include) }).some((file) => file.endsWith('.cs'));
export const countSources = (root, config) => listFiles(root, { ...config, include: csharpInclude(config.include) }).filter((file) => file.endsWith('.cs')).length;

const hash = (bytes) => createHash('sha256').update(bytes).digest('hex');
const metadataFile = (file) => /(?:^|\/)[^/]*\.(?:csproj|sln)$/.test(file);
const isCSharpSource = (file) => file.endsWith('.cs');
// SDK-style build output never belongs to source analysis, matching the
// adapter-level exclusion precedent of Go's vendor/testdata rule.
const buildOutputPart = (file) => file.split('/').some((part) => part === 'bin' || part === 'obj');

const LIMITATIONS = [
  'Only source captured under the analyzed root is read. The target is never restored, built or executed; MSBuild evaluation, NuGet restore, analyzers and source generators are outside this analysis.',
  'Project ownership is the nearest ancestor directory holding a csproj file, an approximation of SDK-style compile globbing. Explicit Compile Remove/Update items, linked files, shared projects and multi-project directories are not reconstructed.',
  'Type references bind through Roslyn compilations over captured source with the host runtime assemblies as references. Third-party package types do not bind: they are reported as unbound evidence, never as edges. A using directive alone is not a dependency.',
  'Cross-project binding follows declared ProjectReference entries with literal paths. References inside conditions, property expansions or solution-level dependencies are not followed.',
  'Invocation call collection is not part of this adapter revision: calls coverage is unavailable rather than empty. Pattern combinators, when-clauses and field/property initializer lambdas are outside function measurement.',
  'Unbound names are classified internal or external by namespace comparison with captured declarations. This classification is a heuristic for coverage reporting and never produces edges.',
];

function invalidCsharpScope(scope) {
  if (scope === undefined) return false;
  if (scope === null) return true;
  if (typeof scope !== 'object') return true;
  if (Array.isArray(scope)) return true;
  return Object.keys(scope).length > 0;
}

function validateConfig(config) {
  if (!invalidCsharpScope(config.csharp)) return;
  fail('extract/csharp-config-invalid', 'The csharp scope currently accepts no settings; remove the csharp key.', {
    subject: { option: 'config.csharp' }, supportedFixes: ['remove the csharp key from the analysis config'],
  });
}

function sourceRangeFor(sourceText, fn) {
  // rangeText applies the CRLF line policy the schema validator uses, so the
  // digest here is exactly what schemas/semantics.mjs recomputes. A range that
  // cannot slice is omitted rather than emitted invalid.
  const range = { line: fn.line, column: fn.column, endLine: fn.endLine, endColumn: fn.endColumn };
  const slice = rangeText(sourceText, range, 'csharp');
  if (slice === null) return null;
  return { ...range, sha256: hash(Buffer.from(slice, 'utf8')) };
}

function exclusionReason(file, include, exclude) {
  if (!include(file)) return 'config-include-exclude';
  if (exclude(file)) return 'config-include-exclude';
  if (buildOutputPart(file)) return 'csharp-build-output-excluded';
  return null;
}

function selectSources(tree, config) {
  const include = matcher(csharpInclude(config.include));
  const exclude = matcher(config.exclude || []);
  const sources = [];
  const excludedFiles = [];
  for (const file of [...tree.contents.keys()].filter(isCSharpSource).sort()) {
    const reason = exclusionReason(file, include, exclude);
    if (reason) excludedFiles.push({ file, reason });
    else sources.push(file);
  }
  return { sources, excludedFiles };
}

function parseProjects(tree, projectFiles) {
  const parsedProjects = [];
  const projectErrors = [];
  for (const file of projectFiles) {
    const parsed = parseProject(file, tree.contents.get(file).toString('utf8'));
    if (parsed.error) projectErrors.push({ file, message: parsed.error });
    else parsedProjects.push(parsed);
  }
  return { parsedProjects, projectErrors };
}

function projectRecord(parsed, sources, owners) {
  return {
    id: parsed.file,
    name: path.posix.basename(parsed.file).replace(/\.csproj$/, ''),
    directory: path.posix.dirname(parsed.file),
    files: sources.filter((file) => owners.get(file) === parsed.file).sort(),
    references: (parsed.references || []).map((includePath) => resolveReference(parsed.file, includePath)),
  };
}

function projectStructure(tree, sources) {
  const projectFiles = [...tree.contents.keys()].filter((file) => file.endsWith('.csproj')).sort();
  const { parsedProjects, projectErrors } = parseProjects(tree, projectFiles);
  const projectIds = new Set(parsedProjects.map((project) => project.file));
  const assignment = assignFiles(sources, parsedProjects.map((project) => project.file));
  const projects = parsedProjects.map((parsed) => projectRecord(parsed, sources, assignment.owners));
  const declaredOutside = projects.flatMap((project) => project.references.filter((ref) => !projectIds.has(ref))
    .map((ref) => ({ project: project.id, reference: ref })));
  return { projectFiles, projectIds, assignment, projects, declaredOutside, projectErrors };
}

function helperInputFor(tree, sources, structure) {
  return {
    sources: Object.fromEntries(sources.map((file) => [file, tree.contents.get(file).toString('base64')])),
    projects: structure.projects.map((project) => ({
      id: project.id,
      name: project.name,
      files: project.files,
      references: project.references.filter((ref) => structure.projectIds.has(ref)),
    })),
    looseFiles: [...structure.assignment.loose].sort(),
  };
}

function unresolvedStatus(status) {
  return ['ambiguous', 'unbound-internal', 'unbound-external'].includes(status);
}

function importRecord(file, reference) {
  if (reference.status === 'source' && reference.target) {
    return {
      from: file, to: reference.target, specifier: reference.specifier,
      kind: 'static', line: reference.line, resolved: true,
    };
  }
  if (!unresolvedStatus(reference.status)) return null;
  return { from: file, specifier: reference.specifier, kind: 'static', line: reference.line, resolved: false };
}

function unresolvedBucket(reference) {
  return reference.status === 'unbound-external' ? 'external' : 'unknown';
}

function referenceRecords(file, analyzed, unresolved) {
  const records = [];
  for (const reference of analyzed.references || []) {
    const record = importRecord(file, reference);
    if (!record) continue;
    records.push(record);
    if (!record.resolved) unresolved[unresolvedBucket(reference)] += 1;
  }
  return records;
}

function functionRecord(file, sourceText, fn) {
  const record = {
    file,
    name: fn.name,
    qualname: fn.qualname,
    syntaxKind: fn.syntaxKind,
    line: fn.line,
    endLine: fn.endLine,
    complexity: fn.complexity,
    nesting: fn.nesting,
    deepestLine: fn.deepestLine,
  };
  const sourceRange = sourceRangeFor(sourceText, fn);
  if (sourceRange) record.sourceRange = sourceRange;
  return record;
}

function emptyCollectedFacts() {
  return {
    files: [],
    imports: [],
    functions: [],
    parseErrors: [],
    unresolved: { external: 0, outside: 0, unknown: 0, opaque: 0 },
  };
}

function collectAnalyzedFile(file, context) {
  const { sourceText, analyzed, config, collected } = context;
  collected.files.push({ path: file, sourceText, loc: lineCount(sourceText), role: classifyRole(file, config.roles) });
  if (!analyzed) return;
  if (analyzed.syntaxError) {
    collected.parseErrors.push({ path: file, message: analyzed.syntaxError });
    return;
  }
  collected.imports.push(...referenceRecords(file, analyzed, collected.unresolved));
  collected.functions.push(...(analyzed.functions || []).map((fn) => functionRecord(file, sourceText, fn)));
}

function collectFacts(sources, tree, config, output) {
  const byFile = new Map((output.files || []).map((file) => [file.path, file]));
  const collected = emptyCollectedFacts();
  for (const file of sources) {
    const sourceText = tree.contents.get(file).toString('utf8');
    collectAnalyzedFile(file, { sourceText, analyzed: byFile.get(file), config, collected });
  }
  return collected;
}

function metadataFiles(tree, projectFiles) {
  const solutionFiles = [...tree.contents.keys()].filter((file) => file.endsWith('.sln')).sort();
  return projectFiles.concat(solutionFiles).sort()
    .map((file) => ({ file, sourceText: tree.contents.get(file).toString('utf8'), sha256: hash(tree.contents.get(file)) }));
}

function scopedProjects(projects, projectIds) {
  return projects.map((project) => ({
    id: project.id,
    name: project.name,
    directory: project.directory,
    files: project.files,
    references: project.references.filter((ref) => projectIds.has(ref)),
  }));
}

function languageScopeFor(context) {
  const { structure, output, reused, sources, excludedFiles, metadata } = context;
  return {
    language: id,
    sdk: { version: output.tool?.runtime || 'unknown', roslyn: output.tool?.roslyn || 'unknown' },
    build: { helperReused: reused, compilation: 'per-project-source-only' },
    projects: scopedProjects(structure.projects, structure.projectIds),
    looseFiles: [...structure.assignment.loose].sort(),
    ambiguousOwnership: structure.assignment.ambiguous,
    declaredReferencesOutsideScope: structure.declaredOutside,
    projectErrors: structure.projectErrors,
    selectedFiles: [...sources].sort(),
    excludedFiles,
    metadata,
    limitations: LIMITATIONS,
  };
}

function rawFacts(context) {
  const { root, output, reused, sources, structure, collected, metadata, excludedFiles } = context;
  return {
    schema_version: 1,
    repository: { ...describeRepository(root), language: id, adapter: `roslyn@${output.tool?.roslyn || 'unknown'}`, adapterRevision: REVISION },
    files: collected.files,
    packageMarkers: structure.projectFiles,
    imports: collected.imports,
    symbols: [],
    functions: collected.functions,
    calls: [],
    ...(collected.parseErrors.length ? { parse_errors: collected.parseErrors } : {}),
    unresolved: collected.unresolved,
    languageScope: languageScopeFor(context),
  };
}

export function extract(root, config, { onCapture } = {}) {
  validateConfig(config);
  const tree = snapshotTree(root, (file) => isCSharpSource(file) || metadataFile(file));
  const { sources, excludedFiles } = selectSources(tree, config);
  const structure = projectStructure(tree, sources);
  const { assembly, dotnet, reused } = ensureHelper();
  const output = runHelper(assembly, dotnet, helperInputFor(tree, sources, structure));
  const collected = collectFacts(sources, tree, config, output);
  const metadata = metadataFiles(tree, structure.projectFiles);

  onCapture?.({
    coverage: 'source-only', model: null,
    options: { projects: structure.projects.length, helper: output.tool, reused },
    reads: metadata.map((input) => [path.join(root, input.file), input.sourceText]),
  });

  return rawFacts({ root, output, reused, sources, structure, collected, metadata, excludedFiles });
}
