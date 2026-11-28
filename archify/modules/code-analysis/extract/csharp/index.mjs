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

function csharpInclude(include) {
  // Keep the shared defaults stable for existing comparison receipts.
  return include?.length === DEFAULT_INCLUDE.length && DEFAULT_INCLUDE.every((glob, index) => glob === include[index])
    ? CSHARP_INCLUDE : include;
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

function validateConfig(config) {
  if (config.csharp !== undefined && (config.csharp === null || typeof config.csharp !== 'object' || Array.isArray(config.csharp) || Object.keys(config.csharp).length > 0)) {
    fail('extract/csharp-config-invalid', 'The csharp scope currently accepts no settings; remove the csharp key.', {
      subject: { option: 'config.csharp' }, supportedFixes: ['remove the csharp key from the analysis config'],
    });
  }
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

export function extract(root, config, { onCapture } = {}) {
  validateConfig(config);
  const tree = snapshotTree(root, (file) => isCSharpSource(file) || metadataFile(file));
  const include = matcher(csharpInclude(config.include));
  const exclude = matcher(config.exclude || []);

  const sources = [];
  const excludedFiles = [];
  for (const file of [...tree.contents.keys()].filter(isCSharpSource).sort()) {
    const reason = !include(file) || exclude(file) ? 'config-include-exclude'
      : buildOutputPart(file) ? 'csharp-build-output-excluded' : null;
    if (reason) excludedFiles.push({ file, reason });
    else sources.push(file);
  }

  const projectFiles = [...tree.contents.keys()].filter((file) => file.endsWith('.csproj')).sort();
  const parsedProjects = [];
  const projectErrors = [];
  for (const file of projectFiles) {
    const text = tree.contents.get(file).toString('utf8');
    const parsed = parseProject(file, text);
    if (parsed.error) { projectErrors.push({ file, message: parsed.error }); continue; }
    parsedProjects.push(parsed);
  }

  const projectIds = new Set(parsedProjects.map((p) => p.file));
  const assignment = assignFiles(sources, parsedProjects.map((p) => p.file));
  const projects = parsedProjects.map((parsed) => {
    const files = sources.filter((file) => assignment.owners.get(file) === parsed.file).sort();
    return {
      id: parsed.file,
      name: path.posix.basename(parsed.file).replace(/\.csproj$/, ''),
      directory: path.posix.dirname(parsed.file),
      files,
      references: (parsed.references || []).map((includePath) => resolveReference(parsed.file, includePath))
        .filter((resolved) => resolved !== null),
      declaredReferences: parsed.references || [],
    };
  });
  const declaredOutside = projects.flatMap((project) => project.references.filter((ref) => !projectIds.has(ref))
    .map((ref) => ({ project: project.id, reference: ref })));

  const helperInput = {
    sources: Object.fromEntries(sources.sort().map((file) => [file, tree.contents.get(file).toString('base64')])),
    projects: projects.map((project) => ({ id: project.id, name: project.name, files: project.files, references: project.references.filter((ref) => projectIds.has(ref)) })),
    looseFiles: assignment.loose.sort(),
  };

  const { assembly, dotnet, reused } = ensureHelper();
  const output = runHelper(assembly, dotnet, helperInput);
  const byFile = new Map((output.files || []).map((file) => [file.path, file]));

  const files = [];
  const imports = [];
  const functions = [];
  const parseErrors = [];
  const unresolved = { external: 0, outside: 0, unknown: 0, opaque: 0 };

  for (const file of sources.sort()) {
    const sourceBytes = tree.contents.get(file);
    const sourceText = sourceBytes.toString('utf8');
    const role = classifyRole(file, config.roles);
    files.push({ path: file, sourceText, loc: lineCount(sourceText), role });
    const analyzed = byFile.get(file);
    if (!analyzed) continue;
    if (analyzed.syntaxError) {
      parseErrors.push({ path: file, message: analyzed.syntaxError });
      continue;
    }
    for (const reference of analyzed.references || []) {
      if (reference.status === 'source' && reference.target) {
        imports.push({
          from: file, to: reference.target, specifier: reference.specifier,
          kind: 'static', line: reference.line, resolved: true,
        });
        continue;
      }
      const bucket = reference.status === 'unbound-external' ? 'external' : 'unknown';
      if (reference.status === 'ambiguous' || reference.status === 'unbound-internal' || reference.status === 'unbound-external') {
        unresolved[bucket] += 1;
        imports.push({ from: file, specifier: reference.specifier, kind: 'static', line: reference.line, resolved: false });
      }
    }
    for (const fn of analyzed.functions || []) {
      const sourceRange = sourceRangeFor(sourceText, fn);
      functions.push({
        file,
        name: fn.name,
        qualname: fn.qualname,
        syntaxKind: fn.syntaxKind,
        line: fn.line,
        endLine: fn.endLine,
        complexity: fn.complexity,
        nesting: fn.nesting,
        deepestLine: fn.deepestLine,
        ...(sourceRange ? { sourceRange } : {}),
      });
    }
  }

  const metadata = projectFiles.concat([...tree.contents.keys()].filter((file) => file.endsWith('.sln')).sort())
    .sort().map((file) => ({ file, sourceText: tree.contents.get(file).toString('utf8'), sha256: hash(tree.contents.get(file)) }));

  onCapture?.({
    coverage: 'source-only', model: null,
    options: { projects: projects.length, helper: output.tool, reused },
    reads: metadata.map((input) => [path.join(root, input.file), input.sourceText]),
  });

  return {
    schema_version: 1,
    repository: { ...describeRepository(root), language: id, adapter: `roslyn@${output.tool?.roslyn || 'unknown'}`, adapterRevision: REVISION },
    files,
    packageMarkers: projectFiles,
    imports,
    symbols: [],
    functions,
    calls: [],
    ...(parseErrors.length ? { parse_errors: parseErrors } : {}),
    unresolved,
    languageScope: {
      language: id,
      sdk: { version: output.tool?.runtime || 'unknown', roslyn: output.tool?.roslyn || 'unknown' },
      build: { helperReused: reused, compilation: 'per-project-source-only' },
      projects: projects.map((project) => ({
        id: project.id, name: project.name, directory: project.directory,
        files: project.files, references: project.references.filter((ref) => projectIds.has(ref)),
      })),
      looseFiles: assignment.loose.sort(),
      ambiguousOwnership: assignment.ambiguous,
      declaredReferencesOutsideScope: declaredOutside,
      projectErrors,
      selectedFiles: sources.sort(),
      excludedFiles,
      metadata,
      limitations: LIMITATIONS,
    },
  };
}
