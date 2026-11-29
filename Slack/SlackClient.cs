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
using SlackNet;
using SlackNet.Blocks;
using SlackNet.WebApi;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace DaleGhent.NINA.GroundStation.Slack {

    public class SlackClient {
        private readonly ISlackApiClient slack;

        public SlackClient() : this(GroundStation.GroundStationConfig.SlackOAuthToken) { }

        internal SlackClient(string oauthToken) {
            OAuthToken = string.IsNullOrEmpty(oauthToken)
                ? throw new Exception("Slack OAuth token is not set")
                : oauthToken;

            slack = new SlackServiceBuilder()
                        .UseApiToken(OAuthToken)
                        .GetApiClient();
        }

        internal SlackClient(ISlackApiClient api) {
            slack = api;
        }

        public async Task PostMessage(Channel channel, string message) {
            try {
                var msg = new Message {
                    Text = message,
                    Channel = channel.Name,
                };

                var response = await slack.Chat.PostMessage(msg);
            } catch (Exception ex) {
                throw new Exception($"Failed to send Slack message: {ex.Message}");
            }
        }

        internal Task PostImage(SlackImage message, byte[] bytes, CancellationToken token) =>
            PostUploadedImage(message, UploadImage(message, bytes, token), token);

        private async Task<string> UploadImage(SlackImage slackImage, byte[] bytes, CancellationToken token) {
            try {
                Logger.Debug($"Uploading file: {slackImage.FileName}, {bytes.Length} bytes");

                using var stream = new MemoryStream(bytes, writable: false);
                var fileUpload = new FileUpload(slackImage.FileName, stream) {
                    AltText = slackImage.Title,
                    Title = slackImage.Title,
                };

                var fileRef = await slack.Files.Upload(fileUpload, cancellationToken: token);

                Logger.Debug($"Uploaded file: {slackImage.FileName}, ID: {fileRef.Id}, Title: {fileRef.Title}");
                return fileRef.Id;
            } catch (Exception ex) when (!token.IsCancellationRequested) {
                throw new Exception($"Failed to upload Slack image: {ex.Message}", ex);
            }
        }

        private async Task PostUploadedImage(SlackImage slackImage, Task<string> upload, CancellationToken token) {
            var fileId = await upload;
            // Slack needs time to process the uploaded file before it can be referenced in a message.
            await Task.Delay(TimeSpan.FromSeconds(2), token);

            try {
                var msg = new Message {
                    Channel = slackImage.Channel.Id,
                    Blocks = [
                        new HeaderBlock {
                            Text = new PlainText(slackImage.Title),
                        },
                        new SectionBlock {
                            Text = new Markdown(slackImage.BodyText),
                        },
                        new ImageBlock {
                            AltText = slackImage.Title,
                            SlackFile = new ImageFileReference {
                                Id = fileId,
                            },
                        }
                    ]
                };

                await slack.Chat.PostMessage(msg, token);
            } catch (Exception ex) when (!token.IsCancellationRequested) {
                throw new Exception($"Failed to send Slack message with image attachment: {ex.Message}", ex);
            }
        }

        public async Task<List<Channel>> GetChannelList() {
            try {
                var list = await slack.Conversations.List(excludeArchived: true, types: [ConversationType.PublicChannel, ConversationType.PrivateChannel]);

                var channels = new List<Channel>();
                foreach (var channel in list.Channels) {
                    if (channel.IsMember && !channel.IsReadOnly) {
                        channels.Add(new Channel {
                            Id = channel.Id,
                            Name = channel.Name,
                            CreateDate = channel.CreatedDate,
                            IsPrivate = channel.IsPrivate,
                            NumMembers = channel.NumMembers,
                        });
                        Logger.Trace($"Adding channel: {channel.Name} ({channel.Id})");
                    }
                }

                return channels;
            } catch (Exception ex) {
                throw new Exception($"Failed to get Slack channel list: {ex.Message}");
            }
        }

        public async Task<BotInfo> GetBotInfo() {
            var auth = await slack.Auth.Test();
            var userInfo = await slack.Users.Info(auth.UserId);

            return new BotInfo {
                WorkspaceName = auth.Team,
                BotName = userInfo.Name,
                BotDisplayName = userInfo.RealName,
            };
        }

        public static IList<string> CommonValidations() {
            var i = new List<string>();

            if (string.IsNullOrEmpty(GroundStation.GroundStationConfig.SlackOAuthToken)) {
                i.Add("Slack OAuth token is missing");
            }

            return i;
        }

        public string OAuthToken { get; private set; }

        [JsonObject(MemberSerialization.OptIn)]
        public class BotInfo {

            [JsonProperty]
            public string WorkspaceName { get; set; }

            [JsonProperty]
            public string BotName { get; set; }

            [JsonProperty]
            public string BotDisplayName { get; set; }
        }
    }
}
