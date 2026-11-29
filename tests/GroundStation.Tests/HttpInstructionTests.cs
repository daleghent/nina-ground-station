using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NINA.Core.Model;
using NINA.Core.Utility.WindowService;
using NINA.Profile;
using NINA.Profile.Interfaces;
using NSubstitute;
using NUnit.Framework;
using HttpInstruction = DaleGhent.NINA.GroundStation.HTTP.HttpClient;
using Plugin = DaleGhent.NINA.GroundStation.GroundStation;

namespace GroundStation.Tests;

public class HttpInstructionTests : ProfileTestBase {
    private static HttpInstruction Instruction() => new(null, null, null, null, null, null, null, null, null, null, null, null);

    [Test]
    public async Task LegacyPasswordMigratesAndAuthenticatesAfterReload() {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        const string password = "migration-test";
        var legacy = new JObject {
            ["HttpAuthPassword"] = password, ["HttpAuthUsername"] = "operator", ["HttpUri"] = $"http://{endpoint}/capture",
        };
        var instruction = Instruction();
        JsonConvert.PopulateObject(legacy.ToString(), instruction);
        var saved = JObject.FromObject(instruction);
        Assert.That(saved["HttpAuthPassword"], Is.Null);
        Assert.That(saved.ToString(), Does.Not.Contain(password));
        var id = instruction.HttpCredentialId.Value;
        var pluginId = PluginOptionsAccessor.GetAssemblyGuid(typeof(Plugin)).Value;
        Assert.That(profiles.ActiveProfile.PluginSettings.TryGetValue(pluginId, $"HttpCredential.{id:N}", out string stored), Is.True);
        Assert.That(stored, Does.Not.Contain(password));

        var reloaded = Instruction();
        JsonConvert.PopulateObject(saved.ToString(), reloaded);
        var send = reloaded.Execute(null, CancellationToken.None);
        using var peer = await listener.AcceptTcpClientAsync().WaitAsync(Timeout);
        using var stream = peer.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        var headers = new List<string>();
        while (await reader.ReadLineAsync().WaitAsync(Timeout) is { Length: > 0 } line) headers.Add(line);
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n"u8.ToArray());
        await send.WaitAsync(Timeout);
        Assert.That(headers, Does.Contain("Authorization: Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("operator:" + password))));

        var clone = (HttpInstruction)reloaded.Clone();
        clone.HttpAuthPassword = "changed";
        Assert.That(clone.HttpCredentialId, Is.Not.EqualTo(id));
        Assert.That(reloaded.HttpAuthPassword, Is.EqualTo(password));
    }

    [Test]
    public async Task MissingReferenceSurvivesEditingAndCannotAuthenticateAcrossProfilesOrOrigins() {
        var instruction = Instruction();
        instruction.HttpUri = "http://$$DESCRIPTION$$/capture";
        instruction.HttpClientDescription = "localhost";
        instruction.HttpAuthUsername = "operator";
        instruction.HttpAuthPassword = "local-password";
        var id = instruction.HttpCredentialId;
        var original = profiles.ActiveProfile;
        var other = Substitute.For<IProfile>();
        other.PluginSettings.Returns(new PluginSettings());
        profiles.ActiveProfile.Returns(other);
        instruction.WindowService = Substitute.For<IWindowService>();
        var dialog = Substitute.For<IDispatcherOperationWrapper>();
        dialog.GetAwaiter().Returns(Task.CompletedTask.GetAwaiter());
        instruction.WindowService.ShowDialog(default).ReturnsForAnyArgs(dialog);
        await instruction.OpenConfigurationWindowCommand.ExecuteAsync(null);
        Assert.That(instruction.HttpCredentialId, Is.EqualTo(id));
        Assert.That(instruction.HttpAuthPassword, Is.Empty);
        Assert.ThrowsAsync<SequenceEntityFailedException>(() => instruction.Execute(null, CancellationToken.None));
        profiles.ActiveProfile.Returns(original);
        Assert.That(instruction.HttpAuthPassword, Is.EqualTo("local-password"));

        instruction.WindowService.ShowDialog(default).ReturnsForAnyArgs(_ => {
            profiles.ActiveProfile.Returns(other);
            return dialog;
        });
        await instruction.OpenConfigurationWindowCommand.ExecuteAsync(null);
        Assert.That(instruction.HttpCredentialId, Is.EqualTo(id));
        Assert.That(instruction.HttpAuthPassword, Is.Empty);

        profiles.ActiveProfile.Returns(original);
        instruction.HttpClientDescription = "127.0.0.1";
        Assert.That(instruction.HttpAuthPassword, Is.Empty);
        Assert.ThrowsAsync<SequenceEntityFailedException>(() => instruction.Execute(null, CancellationToken.None));
    }

    [TestCase(20)]
    [TestCase(42)]
    [TestCase(43)]
    public void TooltipTruncatesOnlyLongUrls(int length) {
        var instruction = Instruction();
        instruction.HttpUri = "http://localhost/".PadRight(length, 'x');
        var preview = length <= 42 ? instruction.HttpUri : instruction.HttpUri[..42] + " ...";
        Assert.That(instruction.HttpClientInstructionToolTip, Does.EndWith("URL: " + preview));
    }
}
