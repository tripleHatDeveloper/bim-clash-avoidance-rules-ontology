using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;
using Autodesk.Revit.UI;
using ClashAvoidancePlugin.Logging;
using ClashAvoidancePlugin.UI;

namespace ClashAvoidancePlugin.Engine
{
    /// <summary>
    /// Result of evaluating a single rule against a Revit element.
    /// </summary>
    public class RuleViolation
    {
        public OntologyRule Rule { get; set; }
        public ElementId ElementId { get; set; }
        public string ElementDescription { get; set; }
        public string ViolationDetail { get; set; }
    }

    /// <summary>
    /// Core rule evaluation engine.
    ///
    /// Nine rules implemented across three disciplines and model management:
    ///
    ///   Model management:
    ///     Rule_LinkedModelsPinned         — linked models must remain pinned
    ///     Rule_ModelSynchronization       — hourly sync for workshared models
    ///
    ///   Architectural:
    ///     Rule_A02_InteriorWallHeight      — wall height vs ceiling threshold minus MEP clearance
    ///     Rule_CeilingSpaceMEPCompliance   — ceiling height meets MEP coordination clearance
    ///     Rule_MEPSpaceRequirements        — rooms and MEP spaces carry coordination clearance parameter
    ///
    ///   Structural:
    ///     Rule_StructuralOpenings          — shaft/duct opening dimensions match MEP specification
    ///     Rule_DimensionalThreshold        — generic project-defined dimensional threshold
    ///
    ///   MEP:
    ///     Rule_MEPInsulation               — insulation thickness meets specification
    ///     Rule_HVACFireProtectionCoPresence — HVAC levels also contain fire protection elements
    /// </summary>
    public class RuleEngine
    {
        // ------------------------------------------------------------------ //
        //  Shared parameter names (defined in SharedParameters.txt)
        // ------------------------------------------------------------------ //
        private const string ParamCeilingHeightThreshold  = "CA_CeilingHeightThreshold";
        private const string ParamMEPClearance            = "CA_MEPClearance";
        private const string ParamDimensionalThreshold    = "CA_DimensionalThreshold";
        private const string ParamRequiredOpeningWidth    = "CA_RequiredOpeningWidth";
        private const string ParamRequiredOpeningHeight   = "CA_RequiredOpeningHeight";
        private const string ParamInsulationThickness     = "CA_InsulationThickness";
        private const string ParamSyncIntervalMinutes     = "CA_SyncIntervalMinutes";

        // Default fallback values (millimetres)
        private const double DefaultCeilingHeightMm   = 2700.0;
        private const double DefaultMEPClearanceMm    = 300.0;
        private const double DefaultSyncIntervalMin   = 60.0;
        private const double OpeningToleranceMm       = 5.0;

        // Revit internal unit is decimal feet
        private static double MmToFeet(double mm) => mm / 304.8;
        private static double FeetToMm(double ft)  => ft * 304.8;

        // Last recorded sync time (session-level)
        private static DateTime _lastSyncTime = DateTime.Now;

        public static void RecordSyncTime() => _lastSyncTime = DateTime.Now;

        // ------------------------------------------------------------------ //
        //  Element-to-rule cache
        // ------------------------------------------------------------------ //
        private static readonly Dictionary<BuiltInCategory, List<string>> CategoryRuleMap
            = new Dictionary<BuiltInCategory, List<string>>
        {
            { BuiltInCategory.OST_RvtLinks,
                new List<string> { "Rule_LinkedModelsPinned" } },

            { BuiltInCategory.OST_Walls,
                new List<string>
                {
                    "Rule_A02_InteriorWallHeight",
                    "Rule_DimensionalThreshold"
                }
            },
            { BuiltInCategory.OST_Ceilings,
                new List<string> { "Rule_CeilingSpaceMEPCompliance" } },

            { BuiltInCategory.OST_Rooms,
                new List<string> { "Rule_MEPSpaceRequirements" } },

            { BuiltInCategory.OST_MEPSpaces,
                new List<string> { "Rule_MEPSpaceRequirements" } },

            { BuiltInCategory.OST_ShaftOpening,
                new List<string> { "Rule_StructuralOpenings" } },

            { BuiltInCategory.OST_DuctInsulations,
                new List<string> { "Rule_MEPInsulation" } },

            { BuiltInCategory.OST_PipeInsulations,
                new List<string> { "Rule_MEPInsulation" } },
        };

        // ------------------------------------------------------------------ //
        //  Public entry points
        // ------------------------------------------------------------------ //

        /// <summary>
        /// Evaluates all applicable rules for the given set of modified element IDs.
        /// </summary>
        public List<RuleViolation> EvaluateElements(
            Document doc,
            IEnumerable<ElementId> modifiedIds)
        {
            var violations = new List<RuleViolation>();
            if (doc == null || modifiedIds == null) return violations;

            foreach (ElementId eid in modifiedIds)
            {
                if (eid == null || eid == ElementId.InvalidElementId) continue;
                Element elem = doc.GetElement(eid);
                if (elem == null) continue;

                List<string> applicableRuleIds = GetApplicableRuleIds(elem);
                if (applicableRuleIds.Count == 0) continue;

                foreach (string ruleId in applicableRuleIds)
                {
                    if (!OntologyLoader.Rules.TryGetValue(ruleId, out OntologyRule rule))
                        continue;

                    RuleViolation violation = EvaluateRule(doc, elem, rule);
                    if (violation != null)
                        violations.Add(violation);
                }
            }

            return violations;
        }

        /// <summary>
        /// Evaluates document-level rules: linked model pin status, sync frequency,
        /// and HVAC/fire protection co-presence. Called on save and sync events.
        /// </summary>
        public List<RuleViolation> EvaluateDocumentLevel(Document doc, bool isSyncEvent)
        {
            var violations = new List<RuleViolation>();
            if (doc == null) return violations;

            violations.AddRange(EvaluateLinkedModels(doc));
            violations.AddRange(CheckSyncFrequency(doc, isSyncEvent));
            violations.AddRange(CheckHVACFireProtectionCoPresence(doc));

            return violations;
        }

        /// <summary>
        /// Evaluates linked model pin status across the entire document.
        /// </summary>
        public List<RuleViolation> EvaluateLinkedModels(Document doc)
        {
            var violations = new List<RuleViolation>();
            if (doc == null) return violations;

            if (!OntologyLoader.Rules.TryGetValue(
                "Rule_LinkedModelsPinned", out OntologyRule rule))
                return violations;

            FilteredElementCollector collector =
                new FilteredElementCollector(doc)
                    .OfCategory(BuiltInCategory.OST_RvtLinks)
                    .WhereElementIsNotElementType();

            foreach (Element linkElem in collector)
            {
                RuleViolation v = EvaluateRule(doc, linkElem, rule);
                if (v != null) violations.Add(v);
            }

            return violations;
        }

        // ------------------------------------------------------------------ //
        //  Rule dispatch
        // ------------------------------------------------------------------ //

        private RuleViolation EvaluateRule(Document doc, Element elem, OntologyRule rule)
        {
            switch (rule.Id)
            {
                case "Rule_LinkedModelsPinned":
                    return CheckLinkedModelPinned(elem, rule);

                case "Rule_A02_InteriorWallHeight":
                    return CheckInteriorWallHeight(doc, elem, rule);

                case "Rule_CeilingSpaceMEPCompliance":
                    return CheckCeilingSpaceMEPCompliance(doc, elem, rule);

                case "Rule_MEPSpaceRequirements":
                    return CheckMEPSpaceRequirements(elem, rule);

                case "Rule_StructuralOpenings":
                    return CheckStructuralOpenings(doc, elem, rule);

                case "Rule_DimensionalThreshold":
                    return CheckDimensionalThreshold(elem, rule);

                case "Rule_MEPInsulation":
                    return CheckMEPInsulation(doc, elem, rule);

                default:
                    return null;
            }
        }

        // ------------------------------------------------------------------ //
        //  Rule 1: Linked models must be pinned
        // ------------------------------------------------------------------ //
        private RuleViolation CheckLinkedModelPinned(Element elem, OntologyRule rule)
        {
            Parameter pinnedParam = elem.get_Parameter(BuiltInParameter.ELEM_IS_PINNED);
            bool isPinned = (pinnedParam != null && pinnedParam.StorageType == StorageType.Integer)
                ? pinnedParam.AsInteger() == 1
                : elem.Pinned;

            if (!isPinned)
            {
                string linkName = GetElementName(elem);
                return new RuleViolation
                {
                    Rule = rule,
                    ElementId = elem.Id,
                    ElementDescription = $"Linked model '{linkName}' (ID {elem.Id.IntegerValue})",
                    ViolationDetail =
                        $"Linked model '{linkName}' is not pinned. " +
                        "Unpinned linked models may shift during coordination and " +
                        "generate false or misleading clash results."
                };
            }
            return null;
        }

        // ------------------------------------------------------------------ //
        //  Rule 2: Model synchronization frequency
        // ------------------------------------------------------------------ //
        private List<RuleViolation> CheckSyncFrequency(Document doc, bool isSyncEvent)
        {
            var violations = new List<RuleViolation>();

            if (!doc.IsWorkshared) return violations;

            if (isSyncEvent)
            {
                RecordSyncTime();
                return violations;
            }

            if (!OntologyLoader.Rules.TryGetValue(
                "Rule_ModelSynchronization", out OntologyRule rule))
                return violations;

            double intervalMinutes = DefaultSyncIntervalMin;
            try
            {
                Parameter p = doc.ProjectInformation?.LookupParameter(ParamSyncIntervalMinutes);
                if (p != null && p.StorageType == StorageType.Double && p.AsDouble() > 0)
                    intervalMinutes = p.AsDouble();
            }
            catch { }

            double minutesSinceSync = (DateTime.Now - _lastSyncTime).TotalMinutes;

            if (minutesSinceSync > intervalMinutes)
            {
                violations.Add(new RuleViolation
                {
                    Rule = rule,
                    ElementId = ElementId.InvalidElementId,
                    ElementDescription = "Central model synchronization",
                    ViolationDetail =
                        $"The model has not been synchronized with the central model for " +
                        $"{minutesSinceSync:F0} minutes (project interval: {intervalMinutes:F0} minutes). " +
                        "Synchronize to reduce divergence between discipline models."
                });
            }

            return violations;
        }

        // ------------------------------------------------------------------ //
        //  Rule 3: Interior wall height constraint (Rule A02)
        // ------------------------------------------------------------------ //
        private RuleViolation CheckInteriorWallHeight(
            Document doc, Element elem, OntologyRule rule)
        {
            if (!(elem is Wall wall)) return null;

            WallType wallType = wall.WallType;
            if (wallType == null) return null;

            WallKind kind = wallType.Kind;
            if (kind == WallKind.Curtain || kind == WallKind.Stacked) return null;

            Parameter functionParam = wallType.get_Parameter(BuiltInParameter.FUNCTION_PARAM);
            if (functionParam != null && functionParam.AsInteger() != 0) return null;

            Parameter heightParam = elem.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM);
            if (heightParam == null || heightParam.StorageType != StorageType.Double) return null;

            double wallHeightFt = heightParam.AsDouble();

            double ceilingHeightMm = ResolveDoubleParameter(elem, doc, ParamCeilingHeightThreshold, DefaultCeilingHeightMm);
            double mepClearanceMm  = ResolveDoubleParameter(elem, doc, ParamMEPClearance, DefaultMEPClearanceMm);

            double maxAllowedMm = ceilingHeightMm - mepClearanceMm;
            double wallHeightMm = FeetToMm(wallHeightFt);

            if (wallHeightMm > maxAllowedMm)
            {
                return new RuleViolation
                {
                    Rule = rule,
                    ElementId = elem.Id,
                    ElementDescription = $"Wall '{GetElementName(elem)}' (ID {elem.Id.IntegerValue})",
                    ViolationDetail =
                        $"Wall height {wallHeightMm:F0} mm exceeds the maximum allowed " +
                        $"{maxAllowedMm:F0} mm " +
                        $"(ceiling threshold {ceilingHeightMm:F0} mm minus MEP clearance {mepClearanceMm:F0} mm)."
                };
            }
            return null;
        }

        // ------------------------------------------------------------------ //
        //  Rule 4: Ceiling space MEP compliance
        // ------------------------------------------------------------------ //
        private RuleViolation CheckCeilingSpaceMEPCompliance(
            Document doc, Element elem, OntologyRule rule)
        {
            Parameter heightParam = elem.get_Parameter(BuiltInParameter.CEILING_HEIGHTABOVELEVEL_PARAM);
            if (heightParam == null || heightParam.StorageType != StorageType.Double) return null;

            double ceilingHeightFt = heightParam.AsDouble();
            double ceilingHeightMm = FeetToMm(ceilingHeightFt);

            double requiredMm = ResolveDoubleParameter(elem, doc, ParamCeilingHeightThreshold, DefaultCeilingHeightMm);

            if (ceilingHeightMm < requiredMm)
            {
                return new RuleViolation
                {
                    Rule = rule,
                    ElementId = elem.Id,
                    ElementDescription = $"Ceiling '{GetElementName(elem)}' (ID {elem.Id.IntegerValue})",
                    ViolationDetail =
                        $"Ceiling height {ceilingHeightMm:F0} mm is below the MEP coordination " +
                        $"clearance of {requiredMm:F0} mm defined in the BIM Execution Plan."
                };
            }
            return null;
        }

        // ------------------------------------------------------------------ //
        //  Rule 5: MEP space requirements (parameter presence check)
        // ------------------------------------------------------------------ //
        private RuleViolation CheckMEPSpaceRequirements(Element elem, OntologyRule rule)
        {
            Parameter p = elem.LookupParameter(ParamCeilingHeightThreshold);
            bool populated = (p != null &&
                              p.StorageType == StorageType.Double &&
                              p.AsDouble() > 0);

            if (!populated)
            {
                return new RuleViolation
                {
                    Rule = rule,
                    ElementId = elem.Id,
                    ElementDescription = $"Space '{GetElementName(elem)}' (ID {elem.Id.IntegerValue})",
                    ViolationDetail =
                        $"Shared parameter '{ParamCeilingHeightThreshold}' is not populated on this " +
                        "room or MEP space. MEP coordination clearance requirements should be " +
                        "recorded before modelling proceeds."
                };
            }
            return null;
        }

        // ------------------------------------------------------------------ //
        //  Rule 6: Structural openings match MEP specification
        // ------------------------------------------------------------------ //
        private RuleViolation CheckStructuralOpenings(
            Document doc, Element elem, OntologyRule rule)
        {
            double requiredWidthMm  = ResolveDoubleParameter(elem, doc, ParamRequiredOpeningWidth, 0);
            double requiredHeightMm = ResolveDoubleParameter(elem, doc, ParamRequiredOpeningHeight, 0);

            if (requiredWidthMm <= 0 || requiredHeightMm <= 0) return null;

            Parameter widthParam  = elem.get_Parameter(BuiltInParameter.GENERIC_WIDTH);
            Parameter heightParam = elem.get_Parameter(BuiltInParameter.GENERIC_HEIGHT);

            if (widthParam == null || heightParam == null) return null;

            double actualWidthMm  = FeetToMm(widthParam.AsDouble());
            double actualHeightMm = FeetToMm(heightParam.AsDouble());

            bool widthOk  = Math.Abs(actualWidthMm  - requiredWidthMm)  <= OpeningToleranceMm;
            bool heightOk = Math.Abs(actualHeightMm - requiredHeightMm) <= OpeningToleranceMm;

            if (!widthOk || !heightOk)
            {
                return new RuleViolation
                {
                    Rule = rule,
                    ElementId = elem.Id,
                    ElementDescription = $"Opening '{GetElementName(elem)}' (ID {elem.Id.IntegerValue})",
                    ViolationDetail =
                        $"Opening dimensions ({actualWidthMm:F0} x {actualHeightMm:F0} mm) " +
                        $"do not match MEP specification ({requiredWidthMm:F0} x {requiredHeightMm:F0} mm) " +
                        $"within the agreed tolerance of {OpeningToleranceMm:F0} mm."
                };
            }
            return null;
        }

        // ------------------------------------------------------------------ //
        //  Rule 7: Dimensional threshold (generic)
        // ------------------------------------------------------------------ //
        private RuleViolation CheckDimensionalThreshold(Element elem, OntologyRule rule)
        {
            Parameter thresholdParam = elem.LookupParameter(ParamDimensionalThreshold);
            if (thresholdParam == null || thresholdParam.StorageType != StorageType.Double) return null;

            double thresholdMm = FeetToMm(thresholdParam.AsDouble());
            if (thresholdMm <= 0) return null;

            Parameter heightP = elem.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM)
                             ?? elem.get_Parameter(BuiltInParameter.INSTANCE_HEIGHT_PARAM);
            if (heightP == null || heightP.StorageType != StorageType.Double) return null;

            double dimensionMm = FeetToMm(heightP.AsDouble());

            if (dimensionMm > thresholdMm)
            {
                return new RuleViolation
                {
                    Rule = rule,
                    ElementId = elem.Id,
                    ElementDescription = $"Element '{GetElementName(elem)}' (ID {elem.Id.IntegerValue})",
                    ViolationDetail =
                        $"Height {dimensionMm:F0} mm exceeds the project threshold " +
                        $"{thresholdMm:F0} mm defined in shared parameter '{ParamDimensionalThreshold}'."
                };
            }
            return null;
        }

        // ------------------------------------------------------------------ //
        //  Rule 8: MEP insulation dimensions
        // ------------------------------------------------------------------ //
        private RuleViolation CheckMEPInsulation(
            Document doc, Element elem, OntologyRule rule)
        {
            Parameter thicknessParam = elem.get_Parameter(
                BuiltInParameter.RBS_INSULATION_THICKNESS);
            if (thicknessParam == null || thicknessParam.StorageType != StorageType.Double)
                return null;

            double actualMm = FeetToMm(thicknessParam.AsDouble());

            double requiredMm = ResolveDoubleParameter(elem, doc, ParamInsulationThickness, 0);
            if (requiredMm <= 0) return null;

            if (actualMm < requiredMm)
            {
                return new RuleViolation
                {
                    Rule = rule,
                    ElementId = elem.Id,
                    ElementDescription = $"Insulation '{GetElementName(elem)}' (ID {elem.Id.IntegerValue})",
                    ViolationDetail =
                        $"Insulation thickness {actualMm:F0} mm is below the minimum required " +
                        $"{requiredMm:F0} mm specified in the BIM Execution Plan."
                };
            }
            return null;
        }

        // ------------------------------------------------------------------ //
        //  Rule 9: HVAC and fire protection co-presence (document-level proxy)
        // ------------------------------------------------------------------ //
        private List<RuleViolation> CheckHVACFireProtectionCoPresence(Document doc)
        {
            var violations = new List<RuleViolation>();

            if (!OntologyLoader.Rules.TryGetValue(
                "Rule_HVACFireProtectionCoPresence", out OntologyRule rule))
                return violations;

            // Collect levels that have HVAC ductwork
            var ductCollector = new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_DuctCurves)
                .WhereElementIsNotElementType()
                .ToElements();

            var levelsWithHVAC = new HashSet<ElementId>();
            foreach (Element duct in ductCollector)
            {
                Parameter levelParam = duct.get_Parameter(BuiltInParameter.RBS_START_LEVEL_PARAM)
                                    ?? duct.get_Parameter(BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM);
                if (levelParam != null && levelParam.StorageType == StorageType.ElementId)
                    levelsWithHVAC.Add(levelParam.AsElementId());
            }

            if (levelsWithHVAC.Count == 0) return violations;

            // Collect levels that have fire protection elements
            var fireCategories = new List<BuiltInCategory>
            {
                BuiltInCategory.OST_Sprinklers,
                BuiltInCategory.OST_FireAlarmDevices
            };

            var levelsWithFire = new HashSet<ElementId>();
            foreach (BuiltInCategory cat in fireCategories)
            {
                try
                {
                    var elements = new FilteredElementCollector(doc)
                        .OfCategory(cat)
                        .WhereElementIsNotElementType()
                        .ToElements();

                    foreach (Element e in elements)
                    {
                        Parameter levelParam = e.get_Parameter(BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM);
                        if (levelParam != null && levelParam.StorageType == StorageType.ElementId)
                            levelsWithFire.Add(levelParam.AsElementId());
                    }
                }
                catch { }
            }

            // Report levels with HVAC but no fire protection
            foreach (ElementId levelId in levelsWithHVAC)
            {
                if (!levelsWithFire.Contains(levelId))
                {
                    Element level = doc.GetElement(levelId);
                    string levelName = level != null ? GetElementName(level) : levelId.ToString();

                    violations.Add(new RuleViolation
                    {
                        Rule = rule,
                        ElementId = levelId,
                        ElementDescription = $"Level '{levelName}'",
                        ViolationDetail =
                            $"Level '{levelName}' contains HVAC ductwork but no fire protection " +
                            "elements. HVAC and fire protection systems should be coordinated concurrently."
                    });
                }
            }

            return violations;
        }

        // ------------------------------------------------------------------ //
        //  Helpers
        // ------------------------------------------------------------------ //

        private List<string> GetApplicableRuleIds(Element elem)
        {
            var ids = new List<string>();
            if (elem.Category == null) return ids;

            BuiltInCategory bic = (BuiltInCategory)(int)elem.Category.Id.IntegerValue;
            if (CategoryRuleMap.TryGetValue(bic, out List<string> mapped))
                ids.AddRange(mapped);

            return ids;
        }

        /// <summary>
        /// Resolves a double threshold from: element parameter → project info → default.
        /// Returns value in millimetres.
        /// </summary>
        private double ResolveDoubleParameter(
            Element elem, Document doc,
            string paramName, double defaultMm)
        {
            Parameter p = elem.LookupParameter(paramName);
            if (p != null && p.StorageType == StorageType.Double && p.AsDouble() > 0)
                return FeetToMm(p.AsDouble());

            try
            {
                ProjectInfo projInfo = doc.ProjectInformation;
                if (projInfo != null)
                {
                    Parameter pp = projInfo.LookupParameter(paramName);
                    if (pp != null && pp.StorageType == StorageType.Double && pp.AsDouble() > 0)
                        return FeetToMm(pp.AsDouble());
                }
            }
            catch { }

            return defaultMm;
        }

        private string GetElementName(Element elem)
        {
            try { return elem.Name ?? elem.Id.ToString(); }
            catch { return elem.Id.ToString(); }
        }
    }
}
