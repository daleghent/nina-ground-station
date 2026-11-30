#region "copyright"

/*
    Copyright (c) 2021-2026 Dale Ghent <daleg@elemental.org>

    This Source Code Form is subject to the terms of the Mozilla Public
    License, v. 2.0. If a copy of the MPL was not distributed with this
    file, You can obtain one at http://mozilla.org/MPL/2.0/
*/

#endregion "copyright"

using DaleGhent.NINA.GroundStation.Email;
using DaleGhent.NINA.GroundStation.MetadataClient;
using DaleGhent.NINA.GroundStation.Utilities;
using Newtonsoft.Json;
using NINA.Core.Enum;
using NINA.Core.Model;
using NINA.Core.Utility;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Sequencer.Container;
using NINA.Sequencer.SequenceItem;
using NINA.Sequencer.Trigger;
using NINA.Sequencer.Utility;
using NINA.Sequencer.Validations;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel.Composition;
using System.Threading;
using System.Threading.Tasks;

namespace DaleGhent.NINA.GroundStation.FailuresToEmailTrigger {

    [ExportMetadata("Name", "Failures to Email")]
    [ExportMetadata("Description", "Sends an event via email when a sequence instruction fails")]
    [ExportMetadata("Icon", "Email_SVG")]
    [ExportMetadata("Category", "Ground Station")]
    [Export(typeof(ISequenceTrigger))]
    [JsonObject(MemberSerialization.OptIn)]
    public class FailuresToEmailTrigger : SequenceTrigger, IValidatable, IDisposable {
        private string recipient;

        private ISequenceRootContainer failureHook;
        private sealed record QueuedFailure(SequenceEntityFailureEventArgs Event, EmailDeliverySettings Settings,
            string Recipient, string SubjectTemplate, string BodyTemplate);
        private readonly BackgroundQueueWorker<QueuedFailure> queueWorker;

        private readonly ICameraMediator cameraMediator;
        private readonly IDomeMediator domeMediator;
        private readonly IFilterWheelMediator filterWheelMediator;
        private readonly IFlatDeviceMediator flatDeviceMediator;
        private readonly IFocuserMediator focuserMediator;
        private readonly IGuiderMediator guiderMediator;
        private readonly IRotatorMediator rotatorMediator;
        private readonly ISafetyMonitorMediator safetyMonitorMediator;
        private readonly ISwitchMediator switchMediator;
        private readonly ITelescopeMediator telescopeMediator;
        private readonly IWeatherDataMediator weatherDataMediator;

        private readonly IMetadata metadata;

        [ImportingConstructor]
        public FailuresToEmailTrigger(ICameraMediator cameraMediator,
                             IDomeMediator domeMediator,
                             IFilterWheelMediator filterWheelMediator,
                             IFlatDeviceMediator flatDeviceMediator,
                             IFocuserMediator focuserMediator,
                             IGuiderMediator guiderMediator,
                             IRotatorMediator rotatorMediator,
                             ISafetyMonitorMediator safetyMonitorMediator,
                             ISwitchMediator switchMediator,
                             ITelescopeMediator telescopeMediator,
                             IWeatherDataMediator weatherDataMediator) {
            this.cameraMediator = cameraMediator;
            this.domeMediator = domeMediator;
            this.guiderMediator = guiderMediator;
            this.filterWheelMediator = filterWheelMediator;
            this.flatDeviceMediator = flatDeviceMediator;
            this.focuserMediator = focuserMediator;
            this.guiderMediator = guiderMediator;
            this.rotatorMediator = rotatorMediator;
            this.safetyMonitorMediator = safetyMonitorMediator;
            this.switchMediator = switchMediator;
            this.telescopeMediator = telescopeMediator;
            this.weatherDataMediator = weatherDataMediator;

            metadata = new Metadata(cameraMediator,
                domeMediator, filterWheelMediator, flatDeviceMediator, focuserMediator,
                guiderMediator, rotatorMediator, safetyMonitorMediator, switchMediator,
                telescopeMediator, weatherDataMediator);

            queueWorker = new BackgroundQueueWorker<QueuedFailure>(WorkerFn);

            Recipient = GroundStation.GroundStationConfig.SmtpDefaultRecipients;
        }

        public FailuresToEmailTrigger(FailuresToEmailTrigger copyMe) : this(cameraMediator: copyMe.cameraMediator,
                                                                            domeMediator: copyMe.domeMediator,
                                                                            filterWheelMediator: copyMe.filterWheelMediator,
                                                                            flatDeviceMediator: copyMe.flatDeviceMediator,
                                                                            focuserMediator: copyMe.focuserMediator,
                                                                            guiderMediator: copyMe.guiderMediator,
                                                                            rotatorMediator: copyMe.rotatorMediator,
                                                                            safetyMonitorMediator: copyMe.safetyMonitorMediator,
                                                                            switchMediator: copyMe.switchMediator,
                                                                            telescopeMediator: copyMe.telescopeMediator,
                                                                            weatherDataMediator: copyMe.weatherDataMediator) {
            CopyMetaData(copyMe);
        }

        [JsonProperty]
        public string Recipient {
            get => recipient;
            set {
                recipient = value;
                RaisePropertyChanged();
            }
        }

        public override void Initialize() {
            queueWorker.Start();
        }

        public async override void Teardown() {
            await queueWorker.Stop();
        }

        public void Dispose() {
            queueWorker.Dispose();
            GC.SuppressFinalize(this);
        }

        public override void AfterParentChanged() {
            var root = ItemUtility.GetRootContainer(this.Parent);
            if (root == null && failureHook != null) {
                // When trigger is removed from sequence, unregister event handler
                // This could potentially be skipped by just using weak events instead
                failureHook.FailureEvent -= Root_FailureEvent;
                failureHook = null;
            } else if (root != null && root != failureHook && this.Parent.Status == SequenceEntityStatus.RUNNING) {
                // When dragging the item into the sequence while the sequence is already running
                // Make sure to register the event handler as "SequenceBlockInitialized" is already done.
                // This is done synchronously so it cannot race with SequenceBlockTeardown
                if (failureHook != null) {
                    failureHook.FailureEvent -= Root_FailureEvent;
                }

                failureHook = root;
                failureHook.FailureEvent += Root_FailureEvent;

                // Start() leaves any prior worker to drain its queue in the background
                queueWorker.Start();
            }
            base.AfterParentChanged();
        }

        public override void SequenceBlockInitialize() {
            // Register failure event when the parent context starts
            failureHook = ItemUtility.GetRootContainer(this.Parent);
            if (failureHook != null) {
                failureHook.FailureEvent += Root_FailureEvent;
            }
            base.SequenceBlockInitialize();
        }

        public override void SequenceBlockTeardown() {
            // Unregister failure event when the parent context ends
            failureHook = ItemUtility.GetRootContainer(this.Parent);
            if (failureHook != null) {
                failureHook.FailureEvent -= Root_FailureEvent;
            }
        }

        private async Task Root_FailureEvent(object arg1, SequenceEntityFailureEventArgs arg2) {
            if (arg2.Entity == null) {
                // An exception without context has occurred. Not sure when this can happen
                // Todo: Might be worthwile to send in a different style
                return;
            }

            if (arg2.Entity is FailuresToEmailTrigger || arg2.Entity is SendToEmail.SendToEmail) {
                // Prevent email items to send email failures
                return;
            }

            Logger.Debug($"{this.Name} received FailureEvent from {arg2.Entity.Name}");
            var settings = GroundStation.GroundStationConfig.CaptureFailureEmailSettings();
            await queueWorker.Enqueue(new QueuedFailure(arg2, settings.Delivery, Recipient, settings.Subject, settings.Body));
        }

        private async Task WorkerFn(QueuedFailure failure, CancellationToken token) {
            var item = failure.Event;
            var failedItem = FailedItem.FromEntity(item.Entity, item.Exception);

            Logger.Info($"{this.Name}: Sending message to [{failure.Recipient}] because {failedItem.Name} failed");

            var subject = Utilities.Utilities.ResolveTokens(failure.SubjectTemplate, item.Entity, metadata);
            var body = Utilities.Utilities.ResolveTokens(failure.BodyTemplate, item.Entity, metadata);

            subject = Utilities.Utilities.ResolveFailureTokens(subject, failedItem);
            body = Utilities.Utilities.ResolveFailureTokens(body, failedItem);

            subject = Utilities.ExpressionUtilities.ExpandForEntity(subject, SymbolBroker, item.Entity);
            body = Utilities.ExpressionUtilities.ExpandForEntity(body, SymbolBroker, item.Entity);

            try {
                await EmailCommon.SendNotificationAsync(failure.Settings, failure.Recipient, subject, body, token, smtpConnectAttempts: 3);
            } catch (OperationCanceledException) when (!token.IsCancellationRequested) {
                // A provider timeout ends this send. Only worker cancellation should stop the queue.
                throw new TimeoutException($"{failure.Settings.Provider} timed out sending the failure notification.");
            }
        }

        public override Task Execute(ISequenceContainer context, IProgress<ApplicationStatus> progress, CancellationToken ct) {
            return Task.CompletedTask;
        }

        public override bool ShouldTrigger(ISequenceItem previousItem, ISequenceItem nextItem) {
            return false;
        }

        public override bool ShouldTriggerAfter(ISequenceItem previousItem, ISequenceItem nextItem) {
            return false;
        }

        public IList<string> Issues { get; set; } = new ObservableCollection<string>();

        public bool Validate() {
            var i = new List<string>(EmailCommon.ValidateSettings());

            if (string.IsNullOrEmpty(Recipient)) {
                i.Add("Email recipient is missing");
            }

            if (i != Issues) {
                Issues = i;
                RaisePropertyChanged(nameof(Issues));
            }

            return i.Count == 0;
        }

        public override object Clone() {
            return new FailuresToEmailTrigger(this) {
                Recipient = Recipient,
            };
        }

        public override string ToString() {
            return $"Category: {Category}, Item: {Name}, Recipient: {recipient}";
        }
    }
}
