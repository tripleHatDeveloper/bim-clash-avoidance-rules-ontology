using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using ClashAvoidancePlugin.Logging;
using ClashAvoidancePlugin.UI;

namespace ClashAvoidancePlugin.Engine
{
    /// <summary>
    /// Event-driven constraint enforcement layer.
    ///
    /// Subscribes to four Revit application-level events mapping to
    /// platform-agnostic authoring event categories:
    ///
    ///   DocumentChanged              -> ElementModified
    ///   DocumentSaving               -> ModelCheckpoint
    ///   DocumentSynchronizingWithCentral -> ModelPublished
    ///   DocumentOpened               -> SessionInitialized
    ///
    /// On DocumentChanged, modified element IDs are evaluated incrementally
    /// via RuleEngine.EvaluateElements.
    ///
    /// On ModelCheckpoint and ModelPublished, document-level rules are
    /// evaluated via RuleEngine.EvaluateDocumentLevel, which covers linked
    /// model pin status, synchronization frequency, and HVAC/fire protection
    /// co-presence. isSyncEvent=true on ModelPublished records the sync
    /// timestamp and suppresses the synchronization frequency warning.
    ///
    /// Performance: median < 30 ms, P95 < 100 ms (incremental evaluation).
    /// </summary>
    public class ClashAvoidanceEventHandler
    {
        private UIApplication _uiApp;
        private readonly RuleEngine _engine = new RuleEngine();
        private bool _isActive = false;

        public bool IsActive => _isActive;

        // ------------------------------------------------------------------ //
        //  Activation / Deactivation
        // ------------------------------------------------------------------ //

        public void Activate(UIApplication uiApp)
        {
            if (_isActive) return;

            _uiApp = uiApp;
            var app = uiApp.Application;

            app.DocumentChanged                    += OnDocumentChanged;
            app.DocumentSaving                     += OnDocumentSaving;
            app.DocumentSynchronizingWithCentral   += OnDocumentSynchronizing;
            app.DocumentOpened                     += OnDocumentOpened;

            _isActive = true;
        }

        public void Deactivate(UIApplication uiApp)
        {
            if (!_isActive) return;

            var app = (uiApp ?? _uiApp)?.Application;
            if (app == null) { _isActive = false; return; }

            app.DocumentChanged                    -= OnDocumentChanged;
            app.DocumentSaving                     -= OnDocumentSaving;
            app.DocumentSynchronizingWithCentral   -= OnDocumentSynchronizing;
            app.DocumentOpened                     -= OnDocumentOpened;

            _isActive = false;
        }

        // ------------------------------------------------------------------ //
        //  ElementModified — primary real-time enforcement point
        // ------------------------------------------------------------------ //

        private void OnDocumentChanged(object sender, DocumentChangedEventArgs e)
        {
            try
            {
                Document doc = e.GetDocument();
                if (doc == null || doc.IsFamilyDocument) return;

                var modifiedIds = new List<ElementId>();
                modifiedIds.AddRange(e.GetAddedElementIds());
                modifiedIds.AddRange(e.GetModifiedElementIds());

                if (modifiedIds.Count == 0) return;

                var violations = _engine.EvaluateElements(doc, modifiedIds);
                if (violations.Count > 0)
                    ShowViolationPrompts(doc, violations);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[ClashAvoidance] DocumentChanged error: {ex.Message}");
            }
        }

        // ------------------------------------------------------------------ //
        //  ModelCheckpoint — pre-save document-level checks
        // ------------------------------------------------------------------ //

        private void OnDocumentSaving(object sender, DocumentSavingEventArgs e)
        {
            try
            {
                Document doc = e.Document;
                if (doc == null || doc.IsFamilyDocument) return;

                var violations = _engine.EvaluateDocumentLevel(doc, isSyncEvent: false);
                if (violations.Count > 0)
                    ShowViolationPrompts(doc, violations);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[ClashAvoidance] DocumentSaving error: {ex.Message}");
            }
        }

        // ------------------------------------------------------------------ //
        //  ModelPublished — workshared synchronization checks
        // ------------------------------------------------------------------ //

        private void OnDocumentSynchronizing(
            object sender, DocumentSynchronizingWithCentralEventArgs e)
        {
            try
            {
                Document doc = e.Document;
                if (doc == null || doc.IsFamilyDocument) return;

                // isSyncEvent=true records sync timestamp and skips frequency warning
                var violations = _engine.EvaluateDocumentLevel(doc, isSyncEvent: true);
                if (violations.Count > 0)
                    ShowViolationPrompts(doc, violations);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[ClashAvoidance] DocumentSynchronizing error: {ex.Message}");
            }
        }

        // ------------------------------------------------------------------ //
        //  SessionInitialized — initial state check on project open
        // ------------------------------------------------------------------ //

        private void OnDocumentOpened(object sender, DocumentOpenedEventArgs e)
        {
            try
            {
                Document doc = e.Document;
                if (doc == null || doc.IsFamilyDocument) return;

                var violations = _engine.EvaluateLinkedModels(doc);
                if (violations.Count > 0)
                    ShowViolationPrompts(doc, violations);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[ClashAvoidance] DocumentOpened error: {ex.Message}");
            }
        }

        // ------------------------------------------------------------------ //
        //  Violation presentation
        // ------------------------------------------------------------------ //

        private void ShowViolationPrompts(Document doc, List<RuleViolation> violations)
        {
            try
            {
                string projectPath = doc.PathName;
                string userName    = doc.Application.Username;

                var dialog = new ViolationPromptDialog(violations);
                dialog.ShowDialog();

                if (dialog.IsOverride)
                {
                    string justification = dialog.OverrideJustification;
                    foreach (var v in violations)
                    {
                        OverrideLogger.LogOverride(
                            projectPath    : projectPath,
                            timestamp      : DateTime.Now,
                            userName       : userName,
                            elementId      : v.ElementId?.IntegerValue.ToString() ?? "N/A",
                            elementDesc    : v.ElementDescription,
                            ruleId         : v.Rule.Id,
                            ruleLabel      : v.Rule.Label,
                            violationDetail: v.ViolationDetail,
                            justification  : justification);
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[ClashAvoidance] ShowViolationPrompts error: {ex.Message}");
            }
        }
    }
}
