using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using DaleGhent.NINA.GroundStation.Mqtt;
using MQTTnet;
using MQTTnet.Server;
using NUnit.Framework;

namespace GroundStation.Tests;

public class MqttPresenceTests : ProfileTestBase {
    [TestCase(false)]
    [TestCase(true)]
    public async Task OrdinaryPublisherNeverRegistersThePresenceWill(bool enabled) {
        config.MqttLwtTopic = "station/status";
        config.MqttLwtLastWillPayload = "offline";
        config.MqttLwtEnabled = enabled;
        var client = new DaleGhent.NINA.GroundStation.Mqtt.MqttClient();
        try {
            Assert.That(client.Prepare().WillMessage, Is.Null);
        } finally {
            await client.Disconnect(CancellationToken.None);
        }
    }

    [Test]
    public async Task PresenceCanRestartWithCurrentSettingsAndPublishesToTheWillTopic() {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var messages = Channel.CreateUnbounded<MqttApplicationMessage>();
        var wills = Channel.CreateUnbounded<MqttApplicationMessage>();
        using var broker = new MqttFactory().CreateMqttServer();
        await broker.StartAsync(new MqttServerOptionsBuilder().WithDefaultEndpoint().WithDefaultEndpointPort(port)
            .WithDefaultEndpointBoundIPAddress(IPAddress.Loopback).WithDefaultEndpointBoundIPV6Address(IPAddress.IPv6Loopback)
            .WithConnectionValidator(c => wills.Writer.TryWrite(c.WillMessage))
            .WithApplicationMessageInterceptor(c => messages.Writer.TryWrite(c.ApplicationMessage)).Build());
        var presence = new LastWillAndTestament(config);
        config.MqttBrokerHost = IPAddress.Loopback.ToString();
        config.MqttBrokerUseTls = false;
        config.MqttBrokerPort = port;
        config.MqttDefaultTopic = "station/regular";
        config.MqttDefaultFailureQoSLevel = 1;
        config.MqttLwtEnabled = true;
        async Task ExpectMessage(ChannelReader<MqttApplicationMessage> reader, string topic, string payload) {
            var message = await reader.ReadAsync().AsTask().WaitAsync(Timeout);
            Assert.That(message.Topic, Is.EqualTo(topic));
            Assert.That(Encoding.UTF8.GetString(message.Payload), Is.EqualTo(payload));
        }
        try {
            foreach (var topic in new[] { "station/status", "station/new-status" }) {
                config.MqttLwtTopic = topic;
                config.MqttLwtBirthPayload = "online " + topic;
                config.MqttLwtLastWillPayload = "lost " + topic;
                config.MqttLwtClosePayload = "close " + topic;
                await presence.StartLwtSession(CancellationToken.None);
                Assert.That(presence.IsConnected, Is.True);
                await ExpectMessage(wills.Reader, topic, "lost " + topic);
                await ExpectMessage(messages.Reader, topic, "online " + topic);
                await presence.StopLwtSession(CancellationToken.None);
                await ExpectMessage(messages.Reader, topic, "close " + topic);
                Assert.That(presence.IsConnected, Is.False);
            }
        } finally {
            await presence.StopLwtSession(CancellationToken.None);
            await broker.StopAsync();
        }
    }
}
