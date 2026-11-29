#region "copyright"

/*
    Copyright (c) 2021-2026 Dale Ghent <daleg@elemental.org>

    This Source Code Form is subject to the terms of the Mozilla Public
    License, v. 2.0. If a copy of the MPL was not distributed with this
    file, You can obtain one at http://mozilla.org/MPL/2.0/
*/

#endregion "copyright"

using DaleGhent.NINA.GroundStation.DiscordWebhook;
using DaleGhent.NINA.GroundStation.Mqtt;
using SlackEvents = DaleGhent.NINA.GroundStation.Slack.SlackEvents;
using NINA.Core.Utility;
using NINA.WPF.Base.Interfaces.Mediator;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace DaleGhent.NINA.GroundStation.Images {
    internal delegate Task ImagePublisher(ImageData frame, EncodedImage image, CancellationToken token);

    internal sealed class ImageService {
        private sealed record Delivery(ImageData Frame, bool Discord, bool Slack, bool Mqtt);

        private readonly Func<ImageData, CancellationToken, Task<EncodedImage>> render;
        private readonly ImagePublisher postDiscord;
        private readonly ImagePublisher postSlack;
        private readonly ImagePublisher publishMqtt;
        private readonly Dictionary<(string Type, string Target), long> counts = [];
        private readonly Channel<Delivery> images = Channel.CreateUnbounded<Delivery>(new() { SingleReader = true });
        private readonly Channel<ImageData> metadata = Channel.CreateUnbounded<ImageData>(new() { SingleReader = true });
        private readonly CancellationTokenSource stopping = new();
        private readonly Task workers;

        public ImageService(Func<ImageData, CancellationToken, Task<EncodedImage>> render,
                            ImagePublisher postDiscord, ImagePublisher postSlack, ImagePublisher publishMqtt) {
            this.render = render;
            this.postDiscord = postDiscord;
            this.postSlack = postSlack;
            this.publishMqtt = publishMqtt;
            workers = Task.WhenAll(
                Run(images.Reader, (delivery, token) => StartUploads(delivery, token).Unwrap(), stopping.Token),
                Run(metadata.Reader, (frame, token) => publishMqtt(frame, null, token), stopping.Token));
        }

        // The save callback serializes admission so counting and queuing use the same order.
        public void Enqueue(ImageSavedEventArgs saved) {
            var config = GroundStation.GroundStationConfig;
            var type = saved.MetaData.Image.ImageType;
            var discord = DiscordWebhookEvents.WantsImage(type);
            var slack = SlackEvents.WantsImage(type);
            var mqtt = MqttEvents.WantsFrame(type);
            var mqttMetadataOnly = mqtt && config.MqttImagePubliserMetadataOnly;
            var mqttImage = mqtt && !mqttMetadataOnly;

            if (discord || slack || mqttImage) {
                var key = (type, saved.MetaData.Target.Name);
                counts.TryGetValue(key, out var count);
                counts[key] = ++count;
                discord = discord && IsDue(count, config.DiscordImageInterval);
                slack = slack && IsDue(count, config.SlackImageInterval);
            }

            if (!discord && !slack && !mqtt) {
                return;
            }

            var frame = new ImageData(saved);
            if (mqttMetadataOnly) {
                metadata.Writer.TryWrite(frame);
            }
            if (discord || slack || mqttImage) {
                images.Writer.TryWrite(new Delivery(frame, discord, slack, mqttImage));
            }
        }

        private static bool IsDue(long count, int interval) => count == 1 || count % Math.Max(1, interval) == 0;

        // End the render scope as soon as the publishers take ownership. The worker
        // awaits their combined task before it starts the next frame.
        private async Task<Task> StartUploads(Delivery delivery, CancellationToken token) {
            var image = await render(delivery.Frame, token);
            token.ThrowIfCancellationRequested();
            return Task.WhenAll(
                delivery.Discord ? postDiscord(delivery.Frame, image, token) : Task.CompletedTask,
                delivery.Slack ? postSlack(delivery.Frame, image, token) : Task.CompletedTask,
                delivery.Mqtt ? publishMqtt(delivery.Frame, image, token) : Task.CompletedTask);
        }

        private static async Task Run<T>(ChannelReader<T> reader, Func<T, CancellationToken, Task> process, CancellationToken token) {
            try {
                while (await reader.WaitToReadAsync(token).ConfigureAwait(false)) {
                    while (reader.TryRead(out var item)) {
                        token.ThrowIfCancellationRequested();
                        try {
                            await process(item, token).ConfigureAwait(false);
                        } catch (OperationCanceledException) when (token.IsCancellationRequested) {
                            return;
                        } catch (Exception ex) {
                            Logger.Error(ex);
                        }
                    }
                }
            } catch (OperationCanceledException) when (token.IsCancellationRequested) {
            }
        }

        public async Task StopAsync() {
            metadata.Writer.TryComplete();
            images.Writer.TryComplete();
            try {
                await stopping.CancelAsync();
                await workers;
            } finally {
                stopping.Dispose();
            }
        }
    }
}
