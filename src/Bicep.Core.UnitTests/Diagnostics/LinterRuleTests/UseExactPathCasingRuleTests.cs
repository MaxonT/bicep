// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Bicep.Core.Analyzers.Linter.Rules;
using Bicep.Core.Diagnostics;
using Bicep.Testing;
using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Bicep.Core.UnitTests.Diagnostics.LinterRuleTests;

// The rule compares each path segment with the directory listing, so it reports the same diagnostics on case-sensitive and
// case-insensitive file systems. Compile errors are ignored because a mismatched path only resolves on a case-insensitive one.
[TestClass]
public class UseExactPathCasingRuleTests : LinterRuleTestsBase
{
    private static string Message(string path, string actualPath)
        => string.Format(CoreResources.UseExactPathCasingRule_MessageFormat, path, actualPath);

    private static void AssertDiagnostics(string bicepText, string[] expectedMessages, params (string path, string contents)[] additionalFiles)
        => AssertLinterRuleDiagnostics(
            UseExactPathCasingRule.Code,
            bicepText,
            expectedMessages,
            new Options(OnCompileErrors.Ignore, AdditionalFiles: additionalFiles));

    [TestMethod]
    public void Load_function_path_with_exact_casing_should_not_produce_diagnostic()
        => AssertDiagnostics("""
            output text string = loadTextContent('data.txt')
            output base64 string = loadFileAsBase64('./data.txt')
            output json object = loadJsonContent('Config.json')
            output yaml object = loadYamlContent('Config.yaml')
            """,
            [],
            ("data.txt", "hello"),
            ("Config.json", "{}"),
            ("Config.yaml", "foo: bar"));

    [TestMethod]
    public void Load_function_paths_with_different_casing_should_produce_diagnostics()
        => AssertDiagnostics("""
            output text string = loadTextContent('Data.txt')
            output base64 string = loadFileAsBase64('./DATA.txt')
            output json object = loadJsonContent('config.json')
            output yaml object = loadYamlContent('config.YAML')
            """,
            [
                $"[1] {Message("Data.txt", "data.txt")}",
                $"[2] {Message("./DATA.txt", "./data.txt")}",
                $"[3] {Message("config.json", "Config.json")}",
                $"[4] {Message("config.YAML", "Config.yaml")}",
            ],
            ("data.txt", "hello"),
            ("Config.json", "{}"),
            ("Config.yaml", "foo: bar"));

    [TestMethod]
    public void Module_path_with_different_casing_should_produce_diagnostic()
        => AssertDiagnostics("""
            module exact 'storage.bicep' = {
              name: 'exact'
            }

            module mismatched 'Storage.bicep' = {
              name: 'mismatched'
            }
            """,
            [
                $"[5] {Message("Storage.bicep", "storage.bicep")}",
            ],
            ("storage.bicep", ""));

    [TestMethod]
    public void Import_path_with_different_casing_should_produce_diagnostic()
        => AssertDiagnostics("""
            import { foo } from 'Types.bicep'

            output foo string = foo
            """,
            [
                $"[1] {Message("Types.bicep", "types.bicep")}",
            ],
            ("types.bicep", """
                @export()
                var foo = 'foo'
                """));

    [TestMethod]
    public void Directory_segment_with_different_casing_should_produce_diagnostic()
    {
        var result = CompileWithFiles("""
            module mismatchedFolder 'Modules/storage.bicep' = {
              name: 'mismatchedFolder'
            }

            output text string = loadTextContent('modules/README.md')
            """,
            ("modules", TestFileData.Directory),
            ("modules/storage.bicep", ""),
            ("modules/readme.md", "hello"));

        result.Diagnostics.Where(d => d.Code == UseExactPathCasingRule.Code).Select(d => d.Message).Should().BeEquivalentTo(
            Message("Modules/storage.bicep", "modules/storage.bicep"),
            Message("modules/README.md", "modules/readme.md"));
    }

    [TestMethod]
    public void Diagnostic_should_have_warning_level_by_default()
    {
        var result = CompileWithFiles(
            "output text string = loadTextContent('Data.txt')",
            ("data.txt", "hello"));

        result.Diagnostics.Should().ContainSingle(d => d.Code == UseExactPathCasingRule.Code)
            .Which.Level.Should().Be(DiagnosticLevel.Warning);
    }

    [TestMethod]
    public void Missing_file_should_not_produce_diagnostic()
        => AssertDiagnostics("""
            output text string = loadTextContent('missing.txt')

            module missing 'Missing.bicep' = {
              name: 'missing'
            }
            """,
            []);

    [TestMethod]
    public void Registry_module_reference_should_not_produce_diagnostic()
        => AssertDiagnostics("""
            module registry 'br/public:avm/res/network/virtual-network:0.1.8' = {
              name: 'registry'
            }
            """,
            []);

    [TestMethod]
    public void Interpolated_path_should_not_produce_diagnostic()
        => AssertDiagnostics("""
            var name = 'Data'
            output text string = loadTextContent('${name}.txt')
            """,
            [],
            ("data.txt", "hello"));

    [TestMethod]
    public void Codefix_changes_module_path_to_casing_on_disk()
        => AssertCodeFix(
            UseExactPathCasingRule.Code,
            string.Format(CoreResources.UseExactPathCasingRule_CodeFix, "storage.bicep"),
            """
            module storage 'Stor|age.bicep' = {
              name: 'storage'
            }
            """,
            """
            module storage 'storage.bicep' = {
              name: 'storage'
            }
            """,
            [("storage.bicep", "")]);

    [TestMethod]
    public void Codefix_changes_load_function_path_to_casing_on_disk()
        => AssertCodeFix(
            UseExactPathCasingRule.Code,
            string.Format(CoreResources.UseExactPathCasingRule_CodeFix, "data.txt"),
            """
            output text string = loadTextContent('Da|ta.txt')
            """,
            """
            output text string = loadTextContent('data.txt')
            """,
            [("data.txt", "hello")]);

    [TestMethod]
    public void Segment_canceled_by_parent_segment_should_not_be_checked()
    {
        // Bicep collapses 'Modules/..' before it resolves the path, so the file resolves whether or not 'Modules' exists.
        const string bicepText = """
            output text string = loadTextContent('Modules/../data.txt')

            module storage 'Modules/../storage.bicep' = {
              name: 'storage'
            }
            """;

        AssertRuleMessages(CompileWithFiles(bicepText, ("data.txt", "hello"), ("storage.bicep", "")));
        AssertRuleMessages(CompileWithFiles(bicepText, ("modules", TestFileData.Directory), ("data.txt", "hello"), ("storage.bicep", "")));
    }

    [TestMethod]
    public void Segment_after_canceled_segment_should_still_be_checked()
        => AssertRuleMessages(
            CompileWithFiles(
                "output text string = loadTextContent('Modules/../modules/README.md')",
                ("modules", TestFileData.Directory),
                ("modules/readme.md", "hello")),
            Message("Modules/../modules/README.md", "Modules/../modules/readme.md"));

    [TestMethod]
    public void Path_to_parent_folder_with_different_casing_should_produce_diagnostic()
    {
        var result = CompileWithFiles("src/main.bicep", """
            import { foo } from '../types/Foo.bicep'
            import { bar } from '../Types/bar.bicep'
            import { baz } from '../types/baz.bicep'

            output foo string = foo
            output bar string = bar
            output baz string = baz
            """,
            ("src", TestFileData.Directory),
            ("types", TestFileData.Directory),
            ("types/foo.bicep", "@export()\nvar foo = 'foo'"),
            ("types/bar.bicep", "@export()\nvar bar = 'bar'"),
            ("types/baz.bicep", "@export()\nvar baz = 'baz'"));

        AssertRuleMessages(
            result,
            Message("../types/Foo.bicep", "../types/foo.bicep"),
            Message("../Types/bar.bicep", "../types/bar.bicep"));
    }

    [TestMethod]
    public void Current_folder_segments_should_be_kept_in_the_corrected_path()
        => AssertRuleMessages(
            CompileWithFiles("""
                output mismatched string = loadTextContent('./x/./Data.txt')
                output exact string = loadTextContent('./x/./data.txt')
                """,
                ("x", TestFileData.Directory),
                ("x/data.txt", "hello")),
            Message("./x/./Data.txt", "./x/./data.txt"));

    [TestMethod]
    public void Codefix_changes_only_the_mismatched_segments()
        => AssertCodeFix(
            UseExactPathCasingRule.Code,
            string.Format(CoreResources.UseExactPathCasingRule_CodeFix, "Modules/../modules/./storage.bicep"),
            """
            module storage 'Modules/../modules/./Stor|age.bicep' = {
              name: 'storage'
            }
            """,
            """
            module storage 'Modules/../modules/./storage.bicep' = {
              name: 'storage'
            }
            """,
            [("modules", TestFileData.Directory), ("modules/storage.bicep", "")]);

    [TestMethod]
    public void File_reference_to_directory_should_not_suggest_a_casing_fix()
        => AssertRuleMessages(
            CompileWithFiles("output text string = loadTextContent('DATA.txt')", ("data.txt", TestFileData.Directory)));

    [TestMethod]
    public void Directory_reference_to_file_should_not_suggest_a_casing_fix()
        => AssertRuleMessages(
            CompileWithFiles("var files = loadDirectoryFileInfo('DATA')", ("data", "contents")));

    [TestMethod]
    public void Directory_reference_with_different_casing_should_produce_diagnostic()
        => AssertRuleMessages(
            CompileWithFiles("var files = loadDirectoryFileInfo('DATA')", ("data", TestFileData.Directory)),
            Message("DATA", "data"));

    private static void AssertRuleMessages(TestCompilationResult result, params string[] expectedMessages)
        => result.Diagnostics.Where(d => d.Code == UseExactPathCasingRule.Code).Select(d => d.Message).Should().BeEquivalentTo(expectedMessages);

    private static TestCompilationResult CompileWithFiles(string bicepText, params (string FilePath, TestFileData FileData)[] additionalFiles)
        => CompileWithFiles("main.bicep", bicepText, additionalFiles);

    private static TestCompilationResult CompileWithFiles(string entryPointPath, string bicepText, params (string FilePath, TestFileData FileData)[] additionalFiles)
        => TestCompiler.ForInMemoryCompilation()
            .CompileWithoutRestore(entryPointPath, [.. additionalFiles, (entryPointPath, bicepText)]);
}
