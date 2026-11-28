// Declared project structure from captured csproj documents. No MSBuild
// evaluation, no imports of props/targets, no NuGet: only literal
// ProjectReference entries are read, and ownership of source files is the
// nearest ancestor project directory — an approximation of SDK-style
// globbing documented in the adapter limitations.
import path from 'node:path';
import { DOMParser } from '../../vendor/deps.cjs';

const elements = (node) => Array.from(node?.childNodes || []).filter((n) => n.nodeType === 1);

function isProjectReference(node) {
  return node.localName === 'ProjectReference';
}

function conditioned(node) {
  return typeof node.getAttribute === 'function' && node.getAttribute('Condition') !== null;
}

// A reference path is usable only when it is literal text: MSBuild property
// expansions, item functions, wildcards, lists and conditions are outside this reader.
export function literalReference(include) {
  const literal = include?.trim();
  if (!literal || /[$%@*?;]/.test(literal)) return null;
  const normalized = literal.split('\\').join('/');
  return relativeLiteral(normalized);
}

function relativeLiteral(normalized) {
  if (normalized.includes('\0')) return null;
  if (normalized.startsWith('/')) return null;
  if (/^[A-Za-z]:/.test(normalized)) return null;
  return normalized;
}

function parseDocument(sourceText) {
  try {
    return {
      document: new DOMParser({ onError(level, message) { if (level !== 'warning') throw new Error(message); } })
        .parseFromString(sourceText, 'text/xml'),
    };
  } catch (error) {
    return { error: `csproj XML could not be parsed: ${error.message}` };
  }
}

function usableProjectReference(item) {
  if (!isProjectReference(item)) return false;
  return !conditioned(item);
}

function groupReferences(group) {
  if (group.localName !== 'ItemGroup' || conditioned(group)) return [];
  return elements(group)
    .filter(usableProjectReference)
    .map((item) => literalReference(item.getAttribute('Include')))
    .filter(Boolean);
}

export function parseProject(file, sourceText) {
  const parsed = parseDocument(sourceText);
  if (parsed.error) return { file, error: parsed.error };
  const root = parsed.document.documentElement;
  if (!root || root.localName !== 'Project') return { file, error: 'not an MSBuild project document' };
  return { file, references: elements(root).flatMap(groupReferences) };
}

// Resolve a ProjectReference relative to the referencing project file into a
// normalized POSIX path. Paths escaping the analyzed root keep their leading
// `..` segments: they cannot become compilation references, but they remain
// visible in declaredReferencesOutsideScope instead of vanishing silently.
export function resolveReference(projectFile, include) {
  const projectDir = path.posix.dirname(projectFile);
  return path.posix.normalize(path.posix.join(projectDir, include));
}

function projectsByDirectory(projectFiles) {
  const byDirectory = new Map();
  for (const projectFile of projectFiles) {
    const dir = path.posix.dirname(projectFile);
    if (!byDirectory.has(dir)) byDirectory.set(dir, []);
    byDirectory.get(dir).push(projectFile);
  }
  for (const list of byDirectory.values()) list.sort();
  return byDirectory;
}

function fileDirectory(file) {
  const dir = path.posix.dirname(file);
  return dir === '.' ? '' : dir;
}

function ownsDirectory(candidate, dir) {
  if (dir === candidate) return true;
  if (candidate === '.') return true;
  return dir.startsWith(`${candidate}/`);
}

function ownerDirectory(file, directories) {
  return directories.find((candidate) => ownsDirectory(candidate, fileDirectory(file)));
}

// Assign each source file to the nearest ancestor directory holding project
// files. A directory with several projects is ambiguous: the first sorted
// project owns the files, and the others are reported in scope.unknowns.
export function assignFiles(sourceFiles, projectFiles) {
  const byDirectory = projectsByDirectory(projectFiles);
  const directories = [...byDirectory.keys()].sort((a, b) => b.length - a.length);
  const ambiguous = directories.filter((dir) => byDirectory.get(dir).length > 1)
    .map((dir) => ({ directory: dir, projects: byDirectory.get(dir) }));
  const owners = new Map();
  const loose = [];
  for (const file of sourceFiles) {
    const owner = ownerDirectory(file, directories);
    if (owner === undefined) loose.push(file);
    else owners.set(file, byDirectory.get(owner)[0]);
  }
  return { owners, loose, ambiguous };
}
