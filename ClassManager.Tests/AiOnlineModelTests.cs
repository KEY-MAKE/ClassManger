using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ClassManager.App.Services;
using Xunit;

namespace ClassManager.Tests;

/// <summary>
/// AI 在线模型目录：/models 响应解析、同族合并取最新、关键字档位表、首选模型重定向。
/// </summary>
public class AiOnlineModelTests
{
    private static readonly List<AiModelOption> Configured = new()
    {
        new() { Id = "Agents-A1", Label = "Agents A1", Cost = 1, Note = "输入 4 / 输出 16 · 上下文 256K · 多模态（支持图片）" },
        new() { Id = "Sage-A1.5", Label = "Sage A1.5", Cost = 1, Note = "输入 4 / 输出 16 · 上下文 512K · 多模态" },
        new() { Id = "Sage-A1.5-Taiyi", Label = "Sage A1.5 太乙", Cost = 1, Note = "输入 32 / 128 · 512K · Agent" },
        new() { Id = "intern-s2", Label = "书生 S2", Cost = 1 },
        new() { Id = "glm-5.3", Label = "GLM-5.3", Cost = 3 },
        new() { Id = "intern-decision-4b", Label = "书生 Decision 4B", Cost = 2 },
        new() { Id = "deepseek-v4.1-flash-1017", Label = "DeepSeek V4.1 Flash", Cost = 3 },
    };

    [Fact]
    public void ParseModelIds_reads_data_ids_dedup_case_insensitive()
    {
        var json = """
        {"object":"list","data":[
          {"id":"deepseek-v4.1-flash-1214"},
          {"id":"glm-5.3"},
          {"id":"DeepSeek-V4.1-Flash-1214"},
          {"name":"no-id"},
          "garbage"
        ]}
        """;

        var ids = AiChatService.ParseModelIds(json);

        Assert.Equal(new[] { "deepseek-v4.1-flash-1214", "glm-5.3" }, ids);
    }

    [Fact]
    public void ParseModelIds_bad_json_returns_empty()
    {
        Assert.Empty(AiChatService.ParseModelIds("not json"));
        Assert.Empty(AiChatService.ParseModelIds("{\"data\":[{\"id\":123}]}"));
        Assert.Empty(AiChatService.ParseModelIds(""));
    }

    [Fact]
    public void Family_helpers_strip_date_suffix_and_compare_versions()
    {
        Assert.Equal("deepseek-v4.1-flash", AiChatService.ModelFamilyKey("deepseek-v4.1-flash-1214"));
        Assert.Equal("deepseek-v4.1-flash", AiChatService.ModelFamilyKey("deepseek-v4.1-flash-1017"));
        Assert.Equal("Sage-A1.5", AiChatService.ModelFamilyKey("Sage-A1.5-1124"));
        Assert.Equal("Sage-A1.5", AiChatService.ModelFamilyKey("Sage-A1.5"));
        Assert.Equal("Sage-A1.5-Taiyi", AiChatService.ModelFamilyKey("Sage-A1.5-Taiyi"));

        Assert.Equal(1214, AiChatService.ModelVersion("deepseek-v4.1-flash-1214"));
        Assert.Equal(1017, AiChatService.ModelVersion("deepseek-v4.1-flash-1017"));
        Assert.Equal(0, AiChatService.ModelVersion("Sage-A1.5"));
        Assert.Equal(0, AiChatService.ModelVersion("glm-5.3"));
    }

    [Fact]
    public void Merge_keeps_only_latest_version_per_family_and_inherits_cost()
    {
        var online = new[]
        {
            "deepseek-v4.1-flash-1017",
            "deepseek-v4.1-flash-1214",
            "Sage-A1.5",
            "Sage-A1.5-1124",
            "glm-5.3",
        };

        var merged = AiChatService.MergeOnlineModels(Configured, online);
        var ids = merged.Select(m => m.Id).ToList();

        // 同族只留最新：1017 被 1214 取代、Sage-A1.5 被 Sage-A1.5-1124 取代
        Assert.Contains("deepseek-v4.1-flash-1214", ids);
        Assert.DoesNotContain("deepseek-v4.1-flash-1017", ids);
        Assert.Contains("Sage-A1.5-1124", ids);
        Assert.DoesNotContain("Sage-A1.5", ids);

        var deepseek = merged.Single(m => m.Id == "deepseek-v4.1-flash-1214");
        Assert.Equal("DeepSeek V4.1 Flash", deepseek.Label);
        Assert.Equal(3, deepseek.Cost);
        Assert.Equal("高消耗", deepseek.CostLabel);
        Assert.Contains("输入 1000 / 输出 4000", deepseek.Note);

        var sage = merged.Single(m => m.Id == "Sage-A1.5-1124");
        Assert.Equal("Sage A1.5", sage.Label);
        Assert.Equal(1, sage.Cost);
        Assert.Equal("低消耗", sage.CostLabel);
    }

    [Fact]
    public void Merge_keeps_variants_apart_and_keeps_configured_only_models()
    {
        var online = new[]
        {
            "Sage-A1.5",
            "Sage-A1.5-1124",
            "Sage-A1.5-Taiyi",
            "glm-5.3",
        };

        var merged = AiChatService.MergeOnlineModels(Configured, online);
        var ids = merged.Select(m => m.Id).ToList();

        Assert.Contains("Sage-A1.5-1124", ids);
        Assert.Contains("Sage-A1.5-Taiyi", ids);   // 太乙是另一个变体，不并进 Sage-A1.5
        Assert.Equal("Sage A1.5 太乙", merged.Single(m => m.Id == "Sage-A1.5-Taiyi").Label);

        // 在线没列的配置模型（intern-decision-4b）仍然保留
        var decision = merged.Single(m => m.Id == "intern-decision-4b");
        Assert.Equal(2, decision.Cost);
        Assert.Equal("书生 Decision 4B", decision.Label);
    }

    [Fact]
    public void Merge_unknown_family_defaults_to_low_cost_and_no_pending_label()
    {
        var merged = AiChatService.MergeOnlineModels(Configured, new[] { "brand-new-model" });

        var fresh = merged.Single(m => m.Id == "brand-new-model");
        Assert.Equal("brand-new-model", fresh.Label);
        Assert.Equal(1, fresh.Cost);
        Assert.Equal("低消耗", fresh.CostLabel);
        Assert.DoesNotContain("待定", fresh.CostLabel);
        Assert.DoesNotContain("待定", fresh.Display);
    }

    [Fact]
    public void Retarget_moves_primary_and_fallbacks_to_latest_family_version()
    {
        var credentials = new AiCredentials
        {
            BaseUrl = "https://example.test/v1",
            Model = "deepseek-v4.1-flash-1017",
            Fallbacks = new List<string> { "Sage-A1.5", "glm-5.3", "kimi-k3.1-pro" },
            Keys = new List<string> { "sk-test" },
            Models = Configured,
        };

        var merged = AiChatService.MergeOnlineModels(
            Configured,
            new[] { "deepseek-v4.1-flash-1017", "deepseek-v4.1-flash-1214", "Sage-A1.5", "Sage-A1.5-1124", "glm-5.3" });

        var retargeted = AiChatService.RetargetModelToLatest(credentials, merged);

        Assert.Equal("deepseek-v4.1-flash-1214", retargeted.Model);
        Assert.Equal("Sage-A1.5-1124", retargeted.Fallbacks[0]);
        Assert.Equal("glm-5.3", retargeted.Fallbacks[1]);
        Assert.Equal("kimi-k3.1-pro", retargeted.Fallbacks[2]);
        Assert.Same(credentials.Keys, retargeted.Keys);
    }

    [Fact]
    public void Retarget_returns_same_instance_when_nothing_changed()
    {
        var credentials = new AiCredentials
        {
            BaseUrl = "https://example.test/v1",
            Model = "glm-5.3",
            Fallbacks = new List<string> { "glm-5.3" },
            Keys = new List<string> { "sk-test" },
        };
        var merged = AiChatService.MergeOnlineModels(Configured, new[] { "glm-5.3" });

        var retargeted = AiChatService.RetargetModelToLatest(credentials, merged);

        Assert.Same(credentials, retargeted);
    }

    [Fact]
    public void Model_marks_vision_capability_from_note()
    {
        Assert.True(new AiModelOption { Note = "输入 1000 / 输出 4000 · 上下文 1M · 多模态" }.SupportsVision);
        Assert.True(new AiModelOption { Note = "多模态（支持图片）" }.SupportsVision);
        Assert.False(new AiModelOption { Note = "输入 8000 / 输出 28000 · 上下文 1M · 大语言" }.SupportsVision);
        Assert.False(new AiModelOption { Note = "" }.SupportsVision);
    }

    [Fact]
    public void TryBuildImageDataUrl_encodes_png_and_skips_missing_or_too_large()
    {
        var dir = Directory.CreateTempSubdirectory("cm-img-url-").FullName;
        try
        {
            var path = Path.Combine(dir, "a.png");
            File.WriteAllBytes(path, new byte[] { 1, 2, 3 });

            var url = AiChatService.TryBuildImageDataUrl(path);

            Assert.Equal("data:image/png;base64," + Convert.ToBase64String(new byte[] { 1, 2, 3 }), url);
            Assert.Null(AiChatService.TryBuildImageDataUrl(Path.Combine(dir, "missing.png")));
            Assert.Null(AiChatService.TryBuildImageDataUrl(path, maxBytes: 2));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Configured_costs_still_map_to_three_labels()
    {
        Assert.Equal("低消耗", new AiModelOption { Cost = 1 }.CostLabel);
        Assert.Equal("中消耗", new AiModelOption { Cost = 2 }.CostLabel);
        Assert.Equal("高消耗", new AiModelOption { Cost = 3 }.CostLabel);
    }
}
