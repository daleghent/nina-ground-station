using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using DaleGhent.NINA.GroundStation.Ifttt;
using DaleGhent.NINA.GroundStation.IpProtocols;
using NUnit.Framework;

namespace GroundStation.Tests;

public class TransportTests {
    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request);
    }

    [TestCase("success")]
    [TestCase("http-error")]
    [TestCase("network-error")]
    public async Task IftttKeyOnlyAppearsInTheOutgoingRequest(string outcome) {
        const string key = "private-test-key";
        var logs = new List<string>();
        var notifications = new List<string>();
        var requests = 0;
        using var transport = new HttpClient(new StubHandler(async request => {
            requests++;
            Assert.That(request.RequestUri.AbsoluteUri, Is.EqualTo($"https://maker.ifttt.com/trigger/frame%20saved/with/key/{key}"));
            Assert.That(request.Method, Is.EqualTo(HttpMethod.Post));
            Assert.That(await request.Content.ReadAsStringAsync(), Is.EqualTo("{}"));
            return outcome switch {
                "success" => new HttpResponseMessage(HttpStatusCode.OK),
                "http-error" => new HttpResponseMessage(HttpStatusCode.Forbidden) { ReasonPhrase = key },
                _ => throw new HttpRequestException("Failed to reach " + request.RequestUri),
            };
        }));
        await IftttCommon.SendIftttWebhook(transport, "{}", "frame saved", key, CancellationToken.None, logs.Add, notifications.Add);
        Assert.That(requests, Is.EqualTo(1));
        Assert.That(logs, Is.Not.Empty);
        Assert.That(notifications.Count, Is.EqualTo(outcome == "success" ? 0 : 1));
        Assert.That(string.Join(" ", logs.Concat(notifications)), Does.Not.Contain(key));
    }

    [TestCase("127.0.0.1")]
    [TestCase("::1")]
    public async Task UdpInstructionDeliversToLoopback(string address) {
        using var receiver = new UdpClient(new IPEndPoint(IPAddress.Parse(address), 0));
        var instruction = new SendUdp(null, null, null, null, null, null, null, null, null, null, null, null) {
            Address = address, Port = (ushort)((IPEndPoint)receiver.Client.LocalEndPoint).Port,
            Payload = "capture", LineTermination = (short)IpCommon.LineTermination.None,
        };
        await instruction.Execute(null, CancellationToken.None);
        var received = await receiver.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(Encoding.ASCII.GetString(received.Buffer), Is.EqualTo("capture"));
    }
}
