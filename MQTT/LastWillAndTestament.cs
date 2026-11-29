#region "copyright"

/*
    Copyright (c) 2021-2026 Dale Ghent <daleg@elemental.org>

    This Source Code Form is subject to the terms of the Mozilla Public
    License, v. 2.0. If a copy of the MPL was not distributed with this
    file, You can obtain one at http://mozilla.org/MPL/2.0/
*/

#endregion "copyright"

using DaleGhent.NINA.GroundStation.Config;
using MQTTnet.Client.Publishing;
using NINA.Core.Utility;
using NINA.Core.Utility.Notification;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace DaleGhent.NINA.GroundStation.Mqtt {

    public class LastWillAndTestament {
        private readonly SemaphoreSlim lifecycle = new(1, 1);
        private volatile MqttClient lwtClient;
        private readonly GroundStationConfig groundStationConfig;

        public LastWillAndTestament(GroundStationConfig groundStationOptions) {
            groundStationConfig = groundStationOptions;
        }

        public async Task StartLwtSession(CancellationToken ct) {
            await lifecycle.WaitAsync(ct);
            try {
                if (!groundStationConfig.MqttLwtEnabled || lwtClient != null) return;
                var topic = groundStationConfig.MqttLwtTopic;
                var client = new MqttClient {
                    Topic = topic,
                    Payload = Utilities.Utilities.ResolveTokens(groundStationConfig.MqttLwtBirthPayload),
                    LastWillTopic = topic,
                    LastWillPayload = Utilities.Utilities.ResolveTokens(groundStationConfig.MqttLwtLastWillPayload),
                    Qos = groundStationConfig.MqttDefaultFailureQoSLevel,
                    Retain = groundStationConfig.MqttDefaultFailureRetain,
                };

                try {
                    await client.Connect(client.Prepare(), ct);
                    var result = await client.Publish(ct);
                    if (result.ReasonCode != MqttClientPublishReasonCode.Success) {
                        var errorMesg = $"Failed to publish LWT message to topic {topic}: {result.ReasonString}";
                        Logger.Error(errorMesg);
                        Notification.ShowError(errorMesg);
                    }
                    lwtClient = client;
                    Logger.Info($"Started MQTT LWT service. Sending to topic {topic}");
                } finally {
                    if (lwtClient == null) await client.Disconnect(CancellationToken.None);
                }
            } catch (Exception ex) {
                Logger.Error($"Error starting MQTT LWT service: {ex.Message}");
            } finally {
                lifecycle.Release();
            }
        }

        public async Task StopLwtSession(CancellationToken ct) {
            await lifecycle.WaitAsync(ct);
            try {
                var client = lwtClient;
                if (client == null) return;
                try {
                    client.Payload = Utilities.Utilities.ResolveTokens(groundStationConfig.MqttLwtClosePayload);
                    await client.Publish(ct);
                } finally {
                    lwtClient = null;
                    await client.Disconnect(CancellationToken.None);
                }
                Logger.Info("Stopped MQTT LWT service");
            } catch (Exception ex) {
                Logger.Error($"Error stopping MQTT LWT service: {ex.Message}");
            } finally {
                lifecycle.Release();
            }
        }

        public bool IsConnected => lwtClient?.IsConnected == true;
    }
}
