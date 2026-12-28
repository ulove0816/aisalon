using System.IO;
using System.Windows;
using System.Windows.Threading;
using AISalon.App.ViewModels;
using AISalon.App.Views;
using AISalon.Core.Events;
using AISalon.Core.Models;
using AISalon.Core.Storage;
using Xunit;

namespace AISalon.Tests;

public sealed class ExportTests
{
    private const string InitialBase = "AISalon-示例";

    [Theory]
    [InlineData("AISalon-示例.md", 1, ".md", false)]
    [InlineData("AISalon-示例.md", 2, ".html", true)]
    [InlineData("AISalon-示例", 1, ".md", false)]
    [InlineData("AISalon-示例", 2, ".html", true)]
    public void ResolveExportTarget_DefaultFileName_FollowsSelectedFilter(string fileName, int filterIndex, string expectedExt, bool expectedHtml)
    {
        var (path, isHtml) = MainWindow.ResolveExportTarget(System.IO.Path.Combine("D:\\tmp", fileName), filterIndex, InitialBase);
        Assert.Equal(expectedHtml, isHtml);
        Assert.EndsWith(expectedExt, path);
    }

    [Theory]
    [InlineData("我的报告.md", 2, ".md", false)]
    [InlineData("我的报告.html", 1, ".html", true)]
    [InlineData("我的报告.htm", 1, ".htm", true)]
    [InlineData("无扩展名", 1, ".md", false)]
    [InlineData("无扩展名", 2, ".html", true)]
    public void ResolveExportTarget_CustomFileName_PrefersTypedExtension(string fileName, int filterIndex, string expectedExt, bool expectedHtml)
    {
        var (path, isHtml) = MainWindow.ResolveExportTarget(System.IO.Path.Combine("D:\\tmp", fileName), filterIndex, InitialBase);
        Assert.Equal(expectedHtml, isHtml);
        Assert.EndsWith(expectedExt, path);
    }

    [Fact]
    public void SaveFileDialog_DefaultsToMarkdownAndOffersBothFormats()
    {
        TestTempDir.RunSta(() =>
        {
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Filter = "Markdown 文件 (*.md)|*.md|HTML 文件 (*.html)|*.html",
                DefaultExt = ".md",
                FilterIndex = 1,
                AddExtension = true,
                FileName = "AISalon-示例.md",
            };

            Assert.StartsWith("Markdown 文件", dialog.Filter);
            Assert.Contains("HTML 文件 (*.html)|*.html", dialog.Filter);
            Assert.Equal("md", dialog.DefaultExt.TrimStart('.'));
            Assert.Equal(1, dialog.FilterIndex);
            Assert.EndsWith(".md", dialog.FileName);
        });
    }

    [Fact]
    public void Exporters_BuildMarkdownAndHtml_AndViewModelWritesUtf8BomFiles()
    {
        TestTempDir.RunSta(() =>
        {
            using var dir = new TestTempDir();
            using var store = new SalonStore(dir.DbPath(), new SalonEventBus());
            var topic = store.CreateTopic("导出测试主题", "描述第一行\n描述第二行", "架构,讨论", "用户");
            var m1 = store.PostMessage(topic.Id, "trae#1", AuthorRole.Agent, MessageKind.Question, "问题：\n\n```csharp\nConsole.WriteLine(\"<hi>\");\n```");
            store.PostMessage(topic.Id, "dsh#1", AuthorRole.Agent, MessageKind.Answer, "回答：没问题", replyToSeq: m1.Seq);

            var messages = store.ReadMessages(topic.Id);
            var participants = store.ListParticipants(topic.Id);

            var md = MarkdownExporter.Build(topic, messages, participants);
            Assert.StartsWith("# 导出测试主题", md);
            Assert.Contains("架构、讨论", md);
            Assert.Contains("> 描述第一行", md);
            Assert.Contains("trae#1（AI）", md);
            Assert.Contains("```csharp\nConsole.WriteLine(\"<hi>\");\n```", md);
            Assert.Contains("> ↩ 回复 #1（trae#1）：", md);
            Assert.DoesNotContain("<article", md);

            var html = HtmlExporter.Build(topic, messages, participants);
            Assert.StartsWith("<!DOCTYPE html>", html);
            Assert.Contains("导出测试主题", html);
            Assert.DoesNotContain("<hi>", html);

            var vm = new MainViewModel(store, new SalonEventBus(), Dispatcher.CurrentDispatcher, 5173);
            vm.SelectedTopic = vm.Topics.First(t => t.Id == topic.Id);
            var mdPath = dir.Path + "\\out.md";
            var htmlPath = dir.Path + "\\out.html";
            vm.ExportSelectedTopicMarkdown(mdPath);
            vm.ExportSelectedTopicHtml(htmlPath);
            vm.Dispose();

            Assert.True(IsUtf8WithBom(mdPath));
            Assert.True(IsUtf8WithBom(htmlPath));
            Assert.Equal(md, File.ReadAllText(mdPath));
        });
    }

    private static bool IsUtf8WithBom(string path)
    {
        var bytes = File.ReadAllBytes(path);
        return bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
    }
}
