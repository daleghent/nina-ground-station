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
using NINA.Profile.Interfaces;
using NINA.WPF.Base.Interfaces.Mediator;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace DaleGhent.NINA.GroundStation.Images {
    internal delegate Task ImagePublisher(ImageData frame, EncodedImage image, CancellationToken token);
    internal delegate Task<EncodedImage> ImageRenderer(ImageData frame, CancellationToken token);

    internal sealed class ImageService {
        private sealed record Delivery(ImageData Frame, ImageRenderer Render, ImagePublisher Discord, ImagePublisher Slack, ImagePublisher Mqtt);

        private readonly Func<IProfile, ImageRenderer> captureRenderer;
        private readonly IProfileService profiles;
        private readonly Func<ImagePublisher> captureDiscord;
        private readonly Func<ImagePublisher> captureSlack;
        private readonly Func<ImagePublisher> captureMqtt;
        private Guid? countingProfileId;
        private readonly Dictionary<(string Type, string Target), long> counts = [];
        private readonly Channel<Delivery> images = Channel.CreateUnbounded<Delivery>(new() { SingleReader = true });
        private readonly Channel<(ImageData Frame, ImagePublisher Publish)> metadata =
            Channel.CreateUnbounded<(ImageData, ImagePublisher)>(new() { SingleReader = true });
        private readonly CancellationTokenSource stopping = new();
        private readonly Task workers;

        public ImageService(IProfileService profiles, Func<IProfile, ImageRenderer> captureRenderer,
                            Func<ImagePublisher> captureDiscord, Func<ImagePublisher> captureSlack, Func<ImagePublisher> captureMqtt) {
            this.profiles = profiles;
            this.captureRenderer = captureRenderer;
            this.captureDiscord = captureDiscord;
            this.captureSlack = captureSlack;
            this.captureMqtt = captureMqtt;
            workers = Task.WhenAll(
                Run(images.Reader, (delivery, token) => StartUploads(delivery, token).Unwrap(), stopping.Token),
                Run(metadata.Reader, (delivery, token) => delivery.Publish(delivery.Frame, null, token), stopping.Token));
        }

        // The save callback serializes admission so counting and queuing use the same order.
        public void Enqueue(ImageSavedEventArgs saved) {
            var config = GroundStation.GroundStationConfig;
            var profile = profiles.ActiveProfile;
            if (countingProfileId != profile.Id) {
                counts.Clear();
                countingProfileId = profile.Id;
            }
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
            var mqttPublisher = mqtt ? Capture(captureMqtt) : null;
            var discordPublisher = discord ? Capture(captureDiscord) : null;
            var slackPublisher = slack ? Capture(captureSlack) : null;
            var imagePublisher = mqttImage ? mqttPublisher : null;
            var withImage = discordPublisher != null || slackPublisher != null || imagePublisher != null;
            var renderer = withImage ? Capture(() => captureRenderer(profile)) : null;

            // Profile selection installs a new profile instance. Discard a partial snapshot
            // if selection overlapped the reads above. Workers use only captured settings.
            if (!ReferenceEquals(profile, profiles.ActiveProfile)) return;
            if (mqttMetadataOnly && mqttPublisher != null) {
                metadata.Writer.TryWrite((frame, mqttPublisher));
            }
            if (renderer != null) {
                images.Writer.TryWrite(new Delivery(frame, renderer, discordPublisher, slackPublisher, imagePublisher));
            }
        }

        // A malformed setting for one destination must not suppress the other deliveries.
        private static T Capture<T>(Func<T> capture) where T : Delegate {
            try {
                return capture();
            } catch (Exception ex) {
                Logger.Error(ex);
                return null;
            }
        }

        private static bool IsDue(long count, int interval) => count == 1 || count % Math.Max(1, interval) == 0;

        // End the render scope as soon as the publishers take ownership. The worker
        // awaits their combined task before it starts the next frame.
        private static async Task<Task> StartUploads(Delivery delivery, CancellationToken token) {
            var image = await delivery.Render(delivery.Frame, token);
            token.ThrowIfCancellationRequested();
            return Task.WhenAll(
                delivery.Discord?.Invoke(delivery.Frame, image, token) ?? Task.CompletedTask,
                delivery.Slack?.Invoke(delivery.Frame, image, token) ?? Task.CompletedTask,
                delivery.Mqtt?.Invoke(delivery.Frame, image, token) ?? Task.CompletedTask);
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
