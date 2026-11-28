export function isStructuralSourceLanguage(language) {
  return ['csharp', 'java', 'rust'].includes(language);
}

export function structuralCycleCopy(language) {
  if (language === 'rust') return {
    name: 'Rust',
    fileNote: 'Rust mod/use declarations are compile-time source relationships, not runtime imports or partial initialization.',
    loadingNote: 'Rust source dependencies do not imply runtime loading order or partial initialization.',
    moduleNote: 'Source references do not establish runtime import order or partial initialization.',
    boundaryFix: 'review package boundaries and public APIs before moving types',
  };
  if (language === 'csharp') return {
    name: 'C#',
    fileNote: 'Type references are compile-time source relationships, not runtime imports or partial initialization.',
    loadingNote: 'Type initialization order and runtime failure were not assessed.',
    moduleNote: 'Project feature-directory grouping does not establish file cycles or type initialization behavior.',
    boundaryFix: 'review project feature-directory boundaries and public APIs before moving types',
  };
  return {
    name: 'Java',
    fileNote: 'Imports and type references do not establish class initialization order or runtime failure.',
    loadingNote: 'Class initialization order and runtime failure were not assessed.',
    moduleNote: 'Directory grouping does not establish file cycles or class initialization behavior.',
    boundaryFix: 'review package boundaries and public APIs before moving types',
  };
}
