using System.Text.Json;
using Base.Accounts;
using Base.Core;
using Dev.Integrations.Runner;
using Dev.Runner;
using Dev.Sessions;

namespace Dev.Tests;

/// <summary>The rules of the two runner settings, the key and its SHA-256, the finder of address and key, and the check of the form "New session" (FORM-02).</summary>
public class RunnerSettingsTests
{
    private static JsonElement J(string json) => JsonDocument.Parse(json).RootElement;

    [Theory]
    [InlineData("http://192.0.2.10:8780", "http://192.0.2.10:8780")]
    [InlineData(" http://runner.example.com/ ", "http://runner.example.com")]
    [InlineData("https://runner.example.com:443", "https://runner.example.com")]
    public void A_good_address_is_stored_in_its_normal_form(string input, string expected) =>
        Assert.Equal(expected, RunnerSettingRules.NormalizeUrl(input));

    [Theory]
    [InlineData("")]
    [InlineData("runner.example.com")]
    [InlineData("ftp://runner.example.com")]
    [InlineData("http://user:pw@runner.example.com")]
    [InlineData("http://runner.example.com/path")]
    [InlineData("http://runner.example.com/?a=1")]
    [InlineData("http://runner.example.com/#x")]
    [InlineData("javascript:alert(1)")]
    [InlineData("http://runner.example.com.")]
    [InlineData("http://192.0.2.10.:8780")]
    [InlineData("http://rünner.example.com")]
    [InlineData("http://runner.exämple.com:8780")]
    public void A_wrong_address_is_refused(string input) => Assert.Null(RunnerSettingRules.NormalizeUrl(input));

    [Fact]
    public void Setting_the_address_and_making_the_key_both_need_a_step_up()
    {
        Assert.Equal("runner.url", new SetRunnerUrl(null!, null!).Info.StepUp);
        Assert.Equal("runner.key", new MakeRunnerKey(null!, null!).Info.StepUp);
    }

    [Fact]
    public void The_general_settings_save_cannot_change_the_address_or_the_key()
    {
        foreach (var key in new[] { RunnerSettingRules.Url, RunnerSettingRules.Key })
        {
            var rule = RunnerSettingRules.All.Single(r => r.Key == key);
            Assert.Null(rule.Normalize(J("\"http://192.0.2.10:8780\"")));
            Assert.Null(rule.Normalize(J("\"\"")));
        }
    }

    [Fact]
    public void The_url_rule_lets_empty_mean_no_runner_and_refuses_non_text()
    {
        Assert.Equal("\"\"", RunnerSettingRules.NormalizeUrlSetting(J("\"  \"")));
        Assert.Equal("\"http://192.0.2.10:8780\"", RunnerSettingRules.NormalizeUrlSetting(J("\"http://192.0.2.10:8780/\"")));
        Assert.Null(RunnerSettingRules.NormalizeUrlSetting(J("5")));
        Assert.Null(RunnerSettingRules.NormalizeUrlSetting(J("\"gopher://x\"")));
    }

    [Fact]
    public void The_key_rule_takes_only_a_sealed_box_of_a_sane_size()
    {
        var sealedText = Convert.ToBase64String(new byte[60]);
        Assert.Equal(JsonSerializer.Serialize(sealedText), RunnerSettingRules.NormalizeKeySetting(J(JsonSerializer.Serialize(sealedText))));
        Assert.Null(RunnerSettingRules.NormalizeKeySetting(J("\"not base64 !!\"")));
        Assert.Null(RunnerSettingRules.NormalizeKeySetting(J($"\"{Convert.ToBase64String(new byte[5])}\"")));
        Assert.Null(RunnerSettingRules.NormalizeKeySetting(J("7")));
        Assert.Equal("\"\"", RunnerSettingRules.NormalizeKeySetting(J("\"\"")));
    }

    [Fact]
    public void A_made_key_is_32_random_bytes_in_base64url_and_its_hash_is_sha256_hex()
    {
        var a = RunnerKeys.Make();
        var b = RunnerKeys.Make();
        Assert.NotEqual(a, b);
        Assert.Equal(43, a.Length);
        Assert.Matches("^[A-Za-z0-9_-]{43}$", a);
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", RunnerKeys.Sha256Hex("abc"));
    }

    private static RunnerLink Link(out SecretBox box)
    {
        box = new SecretBox(Convert.ToBase64String(new byte[32].Select((_, i) => (byte)(i + 1)).ToArray()));
        return new RunnerLink(null!, box);
    }

    [Fact]
    public void The_link_opens_address_and_key_and_says_not_set_for_anything_missing_or_foreign()
    {
        var link = Link(out var box);
        var sealedKey = Convert.ToBase64String(box.Encrypt("the-key", RunnerLink.Owner));
        var stored = new Dictionary<string, string>
        {
            [RunnerSettingRules.Url] = JsonSerializer.Serialize("http://192.0.2.10:8780"),
            [RunnerSettingRules.Key] = JsonSerializer.Serialize(sealedKey),
        };
        var access = link.From(stored);
        Assert.True(access.Ok);
        Assert.Equal("the-key", access.Value.Key);
        Assert.Equal("http://192.0.2.10:8780", access.Value.BaseUrl);

        Assert.Equal(RunnerCodes.NotSet, link.From(new Dictionary<string, string>()).Error!.Code);
        Assert.Equal(RunnerCodes.NotSet, link.From(new Dictionary<string, string> { [RunnerSettingRules.Url] = stored[RunnerSettingRules.Url] }).Error!.Code);
        // a value sealed for another purpose does not open here
        var foreign = Convert.ToBase64String(box.Encrypt("the-key", Guid.NewGuid()));
        var moved = new Dictionary<string, string> { [RunnerSettingRules.Url] = stored[RunnerSettingRules.Url], [RunnerSettingRules.Key] = JsonSerializer.Serialize(foreign) };
        Assert.Equal(RunnerCodes.NotSet, link.From(moved).Error!.Code);
    }

    [Fact]
    public void The_form_new_session_names_every_wrong_field_at_once()
    {
        var (_, error) = new NewSession("", "Bad Account", new string('x', NewSession.MaxPrompt + 1), new string('n', NewSession.MaxName + 1)).Check();
        Assert.NotNull(error);
        Assert.Equal(Validator.Required, error!.Fields!["project"]);
        Assert.Equal(Validator.NotValid, error.Fields["account"]);
        Assert.Equal(Validator.TooLong, error.Fields["prompt"]);
        Assert.Equal(Validator.TooLong, error.Fields["name"]);
    }

    [Fact]
    public void A_good_session_input_is_cleaned_and_a_control_character_is_refused()
    {
        var (clean, error) = new NewSession(" demo-app ", "one", "Do this.\nThen that.", "  ").Check();
        Assert.Null(error);
        Assert.Equal("demo-app", clean.Project);
        Assert.Equal("", clean.Name);
        var (_, bad) = new NewSession("demo-app", "one", "nul\0inside", null).Check();
        Assert.Equal(Validator.NotValid, bad!.Fields!["prompt"]);
        Assert.False(NewSession.IsKebab("../etc"));
        Assert.False(NewSession.IsKebab("-x"));
        Assert.True(NewSession.IsKebab("a1-b2"));
    }

    [Fact]
    public void A_runner_reply_becomes_an_error_with_a_code_that_has_a_text()
    {
        Assert.Equal(RunnerCodes.Offline, RunnerErrors.From(RunnerReply<int>.Fail(RunnerCodes.Offline)).Code);
        Assert.Equal(RunnerCodes.Denied, RunnerErrors.From(RunnerReply<int>.Fail(RunnerCodes.Denied)).Code);
        Assert.Equal("runner_session_gone", RunnerErrors.From(RunnerReply<int>.Fail(RunnerCodes.Refused, "not_found")).Code);
        var refused = RunnerErrors.From(RunnerReply<int>.Fail(RunnerCodes.Refused, "too_many_sessions"));
        Assert.Equal(RunnerCodes.Refused, refused.Code);
        Assert.Contains("too_many_sessions", refused.Message);
    }

    [Theory]
    [InlineData("http://192.0.2.10:8780", "http://192.0.2.10:8780", true)]
    [InlineData("http://192.0.2.10:8780", "http://192.0.2.10:8781", false)]
    [InlineData("http://192.0.2.10:8780", "https://192.0.2.10:8780", false)]
    [InlineData("http://192.0.2.10:8780", "http://192.0.2.11:8780", false)]
    [InlineData("http://runner.example.com", "http://RUNNER.example.com", true)]
    [InlineData("http://192.0.2.10:8780", "", false)]
    [InlineData(null, "http://192.0.2.10:8780", false)]
    public void The_stored_key_stays_only_for_the_same_origin(string? oldUrl, string newUrl, bool stays) => Assert.Equal(stays, RunnerLink.KeepsKey(oldUrl, newUrl));
}
