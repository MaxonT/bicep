// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Bicep.Core.CodeAction;
using Bicep.Core.Diagnostics;
using Bicep.Core.Navigation;
using Bicep.Core.Semantics;
using Bicep.Core.Semantics.Namespaces;
using Bicep.Core.Syntax;
using Bicep.IO.Abstraction;

namespace Bicep.Core.Analyzers.Linter.Rules;

/// <summary>
/// Warns when a relative path to a local file (a module, an import, a using declaration or the path argument
/// of a load function) differs in case from the name of the file or folder on disk. Such a path resolves
/// on a case-insensitive file system (Windows, macOS), but fails on a case-sensitive one (Linux).
/// </summary>
public sealed class UseExactPathCasingRule : LinterRuleBase
{
    public new const string Code = "use-exact-path-casing";

    private static readonly string[] LoadFunctionNames =
    [
        "loadTextContent",
        "loadFileAsBase64",
        "loadJsonContent",
        "loadYamlContent",
        "loadDirectoryFileInfo",
    ];

    public UseExactPathCasingRule() : base(
        code: Code,
        description: CoreResources.UseExactPathCasingRule_Description,
        LinterRuleCategory.PotentialCodeIssues)
    { }

    public override string FormatMessage(params object[] values)
        => string.Format(CoreResources.UseExactPathCasingRule_MessageFormat, values);

    public override IEnumerable<IDiagnostic> AnalyzeInternal(SemanticModel model, DiagnosticLevel diagnosticLevel)
    {
        var fileHandle = model.SourceFile.FileHandle;
        if (!fileHandle.Uri.IsFile)
        {
            yield break;
        }

        foreach (var (pathSyntax, isDirectory) in GetPathSyntaxes(model))
        {
            if (pathSyntax.TryGetLiteralValue() is not { } path ||
                TryGetPathWithActualCasing(fileHandle, path, isDirectory) is not { } correctedPath)
            {
                continue;
            }

            var fix = new CodeFix(
                string.Format(CoreResources.UseExactPathCasingRule_CodeFix, correctedPath),
                isPreferred: true,
                CodeFixKind.QuickFix,
                new CodeReplacement(pathSyntax.Span, SyntaxFactory.CreateStringLiteral(correctedPath).ToString()));

            yield return CreateFixableDiagnosticForSpan(diagnosticLevel, pathSyntax.Span, fix, path, correctedPath);
        }
    }

    private static IEnumerable<(StringSyntax Path, bool IsDirectory)> GetPathSyntaxes(SemanticModel model)
    {
        foreach (var reference in model.SourceFile.ProgramSyntax.Declarations.OfType<IArtifactReferenceSyntax>())
        {
            if (reference.TryGetPath() is { } pathSyntax)
            {
                yield return (pathSyntax, false);
            }
        }

        foreach (var functionName in LoadFunctionNames)
        {
            foreach (var functionCall in SemanticModelHelper.GetFunctionsByName(model, SystemNamespaceType.BuiltInName, functionName, model.SourceFile.ProgramSyntax))
            {
                if (functionCall.Arguments.FirstOrDefault()?.Expression is StringSyntax pathSyntax)
                {
                    yield return (pathSyntax, functionName == "loadDirectoryFileInfo");
                }
            }
        }
    }

    /// <summary>
    /// Walks the given relative path one segment at a time, starting from the folder of the referencing file, and compares
    /// each segment with the entries on disk. Returns the path with the casing found on disk if at least one segment differs
    /// only by case, or null if every segment matches exactly or the path can't be checked (it isn't a plain relative path,
    /// or a segment can't be found).
    /// </summary>
    /// <remarks>
    /// Only the segments Bicep actually resolves are compared. Bicep removes empty and '.' segments and cancels 'name/..'
    /// pairs before it looks the path up (see <c>IOUri.NormalizePath</c>), so a canceled segment such as 'Modules' in
    /// 'Modules/../data.txt' never touches the disk and isn't checked. The returned path keeps the shape of the original
    /// text: only the mismatched segments are replaced, and '.', '..' and canceled segments are left as written.
    /// </remarks>
    private static string? TryGetPathWithActualCasing(IFileHandle referencingFile, string path, bool isDirectory)
    {
        if (path.Length == 0 ||
            path.Contains(':') ||
            path.Contains('\\') ||
            FilePathFacts.IsAbsoluteOnAnyPlatform(path))
        {
            // Registry and template spec references, 'file:' paths, aliases and absolute paths aren't checked.
            return null;
        }

        var segments = path.Split('/');
        var resolvedSegments = GetResolvedSegmentIndexes(segments);
        var correctedSegments = (string[])segments.Clone();
        var directory = referencingFile.GetParent();
        var hasMismatch = false;

        for (var i = 0; i < resolvedSegments.Count; i++)
        {
            var segmentIndex = resolvedSegments[i];
            var segment = segments[segmentIndex];

            if (segment == "..")
            {
                // A '..' left after normalization climbs above the folder of the referencing file.
                if (directory.GetParent() is not { } parent)
                {
                    return null;
                }

                directory = parent;
                continue;
            }

            var isLastSegment = i == resolvedSegments.Count - 1;
            if (TryFindEntry(directory, segment, findFile: isLastSegment && !isDirectory) is not { } entry)
            {
                // Not found (or not readable). A missing file is reported elsewhere.
                return null;
            }

            var actualName = GetEntryName(entry.Uri);
            if (!string.Equals(actualName, segment, StringComparison.Ordinal))
            {
                correctedSegments[segmentIndex] = actualName;
                hasMismatch = true;
            }

            if (!isLastSegment)
            {
                if (entry is not IDirectoryHandle subdirectory)
                {
                    return null;
                }

                directory = subdirectory;
            }
        }

        return hasMismatch ? string.Join('/', correctedSegments) : null;
    }

    /// <summary>
    /// Normalizes the path the way Bicep does before it resolves it: empty and '.' segments are dropped, and a '..' cancels
    /// the name before it. Leading '..' segments that climb above the starting folder are kept. Returns the indexes, in
    /// <paramref name="segments"/>, of the segments that remain.
    /// </summary>
    private static List<int> GetResolvedSegmentIndexes(string[] segments)
    {
        var resolved = new List<int>();

        for (var i = 0; i < segments.Length; i++)
        {
            switch (segments[i])
            {
                case "" or ".":
                    break;
                case ".." when resolved.Count > 0 && segments[resolved[^1]] != "..":
                    resolved.RemoveAt(resolved.Count - 1);
                    break;
                default:
                    resolved.Add(i);
                    break;
            }
        }

        return resolved;
    }

    private static IIOHandle? TryFindEntry(IDirectoryHandle directory, string name, bool findFile)
    {
        List<IIOHandle> entries;
        try
        {
            entries = findFile ? [.. directory.EnumerateFiles()] : [.. directory.EnumerateDirectories()];
        }
        catch (Exception)
        {
            return null;
        }

        if (entries.FirstOrDefault(entry => string.Equals(GetEntryName(entry.Uri), name, StringComparison.Ordinal)) is { } exactMatch)
        {
            return exactMatch;
        }

        var caseInsensitiveMatches = entries
            .Where(entry => string.Equals(GetEntryName(entry.Uri), name, StringComparison.OrdinalIgnoreCase))
            .Take(2)
            .ToArray();

        // If several entries differ from the path only by case (possible on a case-sensitive file system), the intended one is ambiguous.
        return caseInsensitiveMatches.Length == 1 ? caseInsensitiveMatches[0] : null;
    }

    private static string GetEntryName(IOUri uri) => uri.PathSegments.LastOrDefault() ?? "";
}
