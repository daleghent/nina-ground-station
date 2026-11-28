#region "copyright"

/*
    Copyright (c) 2021-2026 Dale Ghent <daleg@elemental.org>

    This Source Code Form is subject to the terms of the Mozilla Public
    License, v. 2.0. If a copy of the MPL was not distributed with this
    file, You can obtain one at http://mozilla.org/MPL/2.0/
*/

#endregion "copyright"

using Newtonsoft.Json;
using NINA.Core.Utility;
using NINA.Image.ImageData;
using NINA.Image.Interfaces;
using NINA.WPF.Base.Interfaces.Mediator;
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

        internal static Task PublishFrame(ImageSavedEventArgs frame, byte[] imageBytes = null, string imageMimeType = null) {
            var metadata = new MetadataObject {
                ImageMetaData = frame.MetaData,
                ImageStatistics = frame.Statistics,
                StarDetectionAnalysis = frame.StarDetectionAnalysis,
                ImagePath = frame.PathToImage.LocalPath,
            };
            return PublishFrame(metadata, imageBytes, imageMimeType);
        }

        private static async Task PublishFrame(MetadataObject metadata, byte[] imageBytes, string imageMimeType) {
            try {
                var config = GroundStation.GroundStationConfig;
                var qos = config.MqttImagePublisherQoSLevel;
                var json = JsonConvert.SerializeObject(metadata, Formatting.None, new NoNanRealConverter());
                await MqttCommon.PublishMessage(config.MqttImagePublisherMetdataTopic, json, qos, config.MqttImagePublisherRetain, CancellationToken.None, "application/json");

                if (imageBytes != null) {
                    await MqttCommon.PublishByteMessage(config.MqttImagePublisherImageTopic, imageBytes, qos, imageMimeType, CancellationToken.None);
                }
            } catch (Exception ex) {
                Logger.Error($"Error sending image to MQTT broker: {ex.Message}");
            }
        }

        public class MetadataObject {
            public ImageMetaData ImageMetaData { get; set; }
            public IImageStatistics ImageStatistics { get; set; }
            public IStarDetectionAnalysis StarDetectionAnalysis { get; set; }
            public string ImagePath { get; set; }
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
