#region "copyright"

/*
    Copyright (c) 2021-2026 Dale Ghent <daleg@elemental.org>

    This Source Code Form is subject to the terms of the Mozilla Public
    License, v. 2.0. If a copy of the MPL was not distributed with this
    file, You can obtain one at http://mozilla.org/MPL/2.0/
*/

#endregion "copyright"

using DaleGhent.NINA.GroundStation.Images;
using Newtonsoft.Json;
using NINA.Core.Utility;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DaleGhent.NINA.GroundStation.Mqtt {
    public class MqttEvents {

        public MqttEvents() {
        }

        internal static bool WantsFrame(string imageType) =>
            GroundStation.GroundStationConfig.MqttImagePubliserEnabled &&
            GroundStation.GroundStationConfig.MqttImageTypesSelected.Split(',').Contains(imageType);

        internal static ImagePublisher CapturePublisher() {
            var config = GroundStation.GroundStationConfig;
            var client = new MqttClient {
                Topic = config.MqttImagePublisherMetdataTopic,
                Qos = config.MqttImagePublisherQoSLevel,
                Retain = config.MqttImagePublisherRetain,
                ContentType = "application/json",
            };
            var imageTopic = config.MqttImagePublisherImageTopic;
            return (frame, image, token) => PublishFrame(client, imageTopic, frame, image, token);
        }

        private static async Task PublishFrame(MqttClient client, string imageTopic, ImageData metadata, EncodedImage image, CancellationToken token) {
            try {
                client.Payload = JsonConvert.SerializeObject(metadata, Formatting.None, new NoNanRealConverter());
                await client.Connect(client.Prepare(), token);
                await client.Publish(token);

                if (image != null) {
                    client.Topic = imageTopic;
                    client.ContentType = image.MimeType;
                    client.BytePayload = image.Bytes;
                    image = null;
                    await client.PublishBytes(token);
                }
            } catch (Exception ex) when (!token.IsCancellationRequested) {
                Logger.Error($"Error sending image to MQTT broker: {ex.Message}");
            } finally {
                client.BytePayload = [];
                await client.Disconnect(token);
            }
        }

        public class NoNanRealConverter : JsonConverter {
            public override bool CanConvert(Type objectType) {
                var type = Nullable.GetUnderlyingType(objectType) ?? objectType;
                return new[] { typeof(float), typeof(double), typeof(decimal) }.Contains(type);
            }

            public override object? ReadJson(JsonReader reader, Type objectType, object? existingValue, JsonSerializer serializer) {
                var nullableBase = Nullable.GetUnderlyingType(objectType);
                var type = nullableBase ?? objectType;
                if (nullableBase != null && reader.TokenType == JsonToken.Null)
                    return null;
                if (type == typeof(double)) {
                    var value = Convert.ToDouble(reader.Value);
                    return double.IsNaN(value) ? null : value;
                } else if (type == typeof(float)) {
                    var value = Convert.ToSingle(reader.Value);
                    return float.IsNaN(value) ? null : value;
                }
                return Convert.ToDecimal(reader.Value);
            }

            public override void WriteJson(JsonWriter writer, object? value, JsonSerializer serializer) {
                if (value == null)
                    writer.WriteNull();
                else if (value is double d && double.IsNaN(d))
                    writer.WriteNull();
                else if (value is float f && float.IsNaN(f))
                    writer.WriteNull();
                else
                    writer.WriteValue(value);
            }
        }
    }
}
