using UnityEngine;
using UnityEditor;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using AjisaiFlow.UnityAgent.SDK;
using AjisaiFlow.UnityAgent.Editor.MCP;

namespace AjisaiFlow.UnityAgent.Editor.Tools
{
    /// <summary>
    /// VRChat SDK publishing tools: authentication status, uploaded-content listing
    /// (Content Manager equivalent) and Build &amp; Publish for avatars/worlds.
    ///
    /// All VRChat SDK types are resolved via reflection so this package still compiles
    /// in projects without the VRChat SDK (same convention as VRChatTools).
    ///
    /// Public visibility is double-gated: the confirmPublic parameter AND a native
    /// modal dialog the human must accept — the calling LLM cannot make content
    /// public on its own.
    /// </summary>
    public static class VRChatUploadTools
    {
        private const string ApiUserTypeName = "VRC.Core.APIUser";
        private const string ApiCredentialsTypeName = "VRC.Core.ApiCredentials";
        internal const string PipelineManagerTypeName = "VRC.Core.PipelineManager";
        // VRCSdkControlPanel lives in the global namespace.
        private const string ControlPanelTypeName = "VRCSdkControlPanel";
        private const string VrcApiTypeName = "VRC.SDKBase.Editor.Api.VRCApi";
        private const string VrcAvatarTypeName = "VRC.SDKBase.Editor.Api.VRCAvatar";
        private const string VrcWorldTypeName = "VRC.SDKBase.Editor.Api.VRCWorld";
        internal const string AvatarBuilderInterfaceName = "VRC.SDK3A.Editor.IVRCSdkAvatarBuilderApi";
        private const string WorldBuilderInterfaceName = "VRC.SDK3.Editor.IVRCSdkWorldBuilderApi";
        private const string SceneDescriptorTypeName = "VRC.SDKBase.VRC_SceneDescriptor";

        /// <summary>
        /// One VRChat API call. Below the MCP client's ~60 s patience (#33); a tool that chains calls
        /// gives each one only what is left of its budget (CallBudget).
        /// </summary>
        private const int ApiCallTimeoutSeconds = 40;
        /// <summary>A call budget with less than this left starts no further API call.</summary>
        private const int MinApiCallSeconds = 5;

        // ─── Authentication ───

        [AgentTool("Check whether the VRChat SDK session is authenticated (logged in). Reports only the status, display name and publish permissions — never credentials. " +
            "If not logged in but saved credentials exist and autoInitialize=true, opens the VRChat SDK Control Panel and waits up to timeoutSeconds for the session to restore. " +
            "timeoutSeconds: default 20, range 3..50 (MCP clients abandon a call at about 60 s; a capped value is reported on a 'note:' line). " +
            "If the session has not restored yet, call again to keep waiting. " +
            "Requires the VRChat SDK.",
            Category = "VRChat Publishing")]
        public static IEnumerator CheckVRChatAuthentication(bool autoInitialize = true, int timeoutSeconds = 20)
        {
            var apiUserType = VRChatTools.FindVrcType(ApiUserTypeName);
            if (apiUserType == null)
            {
                yield return "Error: VRChat SDK not found. Ensure the VRChat SDK (com.vrchat.avatars or com.vrchat.worlds) is installed.";
                yield break;
            }

            if (IsLoggedIn(apiUserType))
            {
                yield return DescribeAuthState(apiUserType);
                yield break;
            }

            bool hasSavedCredentials;
            try { hasSavedCredentials = TryLoadSavedCredentials(); }
            catch { hasSavedCredentials = false; }

            if (!hasSavedCredentials)
            {
                yield return "Not authenticated: no active VRChat session and no saved credentials. " +
                             "Open the VRChat SDK Control Panel (OpenVRChatSdkControlPanel) and ask the user to log in manually.";
                yield break;
            }

            if (!autoInitialize)
            {
                yield return "Not authenticated (yet): saved VRChat credentials exist but the session is not initialized in this Editor session. " +
                             "Call CheckVRChatAuthentication with autoInitialize=true, or open the SDK Control Panel to restore the session.";
                yield break;
            }

            // The SDK restores the saved session from VRCSdkControlPanel's own init path,
            // so opening the panel is the supported way to trigger it.
            string openError = EnsureControlPanelOpen();
            if (openError != null) { yield return openError; yield break; }

            // One call must end before the MCP client gives up on it (#33); a longer wait is a second call.
            int wait = Math.Max(3, EditorStateTools.ClampClientWait(timeoutSeconds, "timeoutSeconds",
                "The SDK keeps restoring the session in the background; call CheckVRChatAuthentication again to keep waiting.",
                out string note));
            double deadline = EditorApplication.timeSinceStartup + wait;
            while (!IsLoggedIn(apiUserType) && EditorApplication.timeSinceStartup < deadline)
                yield return null;

            if (IsLoggedIn(apiUserType))
                yield return note == null ? DescribeAuthState(apiUserType) : DescribeAuthState(apiUserType) + "\n" + note;
            else
                yield return $"Not authenticated: saved credentials exist but the session did not restore within {wait}s. " +
                             "The SDK keeps restoring it in the background, so call CheckVRChatAuthentication again to keep waiting. " +
                             "If it still does not restore, the saved session may have expired — ask the user to log in via the VRChat SDK Control Panel (already opened)." +
                             (note == null ? "" : "\n" + note);
        }

        [AgentTool("Open (and focus) the VRChat SDK Control Panel window. Use it to let the user log in, or to prepare the SDK builders before uploading. Requires the VRChat SDK.",
            Category = "VRChat Publishing")]
        public static string OpenVRChatSdkControlPanel()
        {
            string error = EnsureControlPanelOpen();
            return error ?? "Success: VRChat SDK Control Panel is open.";
        }

        // ─── Content Manager ───

        [AgentTool("List the current user's uploaded VRChat content from the VRChat API (equivalent of the SDK Content Manager tab). " +
            "contentType: 'avatars', 'worlds' or 'both'. Returns ID, name, visibility (releaseStatus), version, last update and platforms per item. " +
            "count: max items per type (1-100). Requires a logged-in VRChat SDK session (see CheckVRChatAuthentication). " +
            "One call stays under 50 s: if the API is slow, 'both' may report one side as skipped; call again for that side.",
            Category = "VRChat Publishing")]
        public static IEnumerator ListVRChatUploadedContent(string contentType = "both", int count = 20, int offset = 0)
        {
            contentType = (contentType ?? "").Trim().ToLowerInvariant();
            if (contentType != "avatars" && contentType != "worlds" && contentType != "both")
            {
                yield return "Error: contentType must be 'avatars', 'worlds' or 'both'.";
                yield break;
            }
            count = Mathf.Clamp(count, 1, 100);
            offset = Mathf.Max(0, offset);

            string guard = RequireSdkAndLogin(out _);
            if (guard != null) { yield return guard; yield break; }

            // Two sequential calls must still answer before the MCP client gives up (#33).
            var budget = new CallBudget();
            // In 'both' mode a failure on one side must not throw away the other side's
            // already-fetched results — degrade to a warning instead.
            bool partial = contentType == "both";
            var sb = new StringBuilder();
            if (contentType == "avatars" || contentType == "both")
            {
                var res = new TaskResult();
                var drive = FetchContentList("avatars", VrcAvatarTypeName, count, offset, res, budget.NextCallSeconds);
                while (drive.MoveNext()) yield return drive.Current;
                if (res.Error != null)
                {
                    if (!partial) { yield return res.Error; yield break; }
                    sb.AppendLine($"Warning: avatar list failed — {res.Error}");
                    sb.AppendLine();
                }
                else
                {
                    AppendAvatarList(sb, res.Value as IEnumerable, offset);
                }
            }
            if (contentType == "both" && budget.Exhausted)
            {
                sb.AppendLine("Warning: world list skipped — the avatar list used up this call's time (MCP clients give up at about 60 s). " +
                              "Call ListVRChatUploadedContent(contentType:'worlds') for it.");
            }
            else if (contentType == "worlds" || contentType == "both")
            {
                var res = new TaskResult();
                var drive = FetchContentList("worlds", VrcWorldTypeName, count, offset, res, budget.NextCallSeconds);
                while (drive.MoveNext()) yield return drive.Current;
                if (res.Error != null)
                {
                    if (!partial) { yield return res.Error; yield break; }
                    sb.AppendLine($"Warning: world list failed — {res.Error}");
                }
                else
                {
                    AppendWorldList(sb, res.Value as IEnumerable, offset);
                }
            }
            yield return sb.ToString().TrimEnd();
        }

        [AgentTool("Get detailed info for one uploaded VRChat content item by ID (avtr_... or wrld_...): name, description, visibility, tags, version, timestamps, author and platforms. " +
            "Requires a logged-in VRChat SDK session.",
            Category = "VRChat Publishing")]
        public static IEnumerator GetVRChatContentInfo(string contentId)
        {
            contentId = (contentId ?? "").Trim();
            bool isAvatar = contentId.StartsWith("avtr_");
            bool isWorld = contentId.StartsWith("wrld_");
            if (!isAvatar && !isWorld)
            {
                yield return "Error: contentId must start with 'avtr_' (avatar) or 'wrld_' (world).";
                yield break;
            }

            string guard = RequireSdkAndLogin(out _);
            if (guard != null) { yield return guard; yield break; }

            // One call, bounded by ApiCallTimeoutSeconds (40 s), so it answers before the MCP client gives up (#33).
            var res = new TaskResult();
            var drive = InvokeApiTask(isAvatar ? "GetAvatar" : "GetWorld",
                new object[] { contentId, true, CancellationToken.None }, res);
            while (drive.MoveNext()) yield return drive.Current;
            if (res.Error != null)
            {
                yield return res.TimedOut ? res.Error + " Call GetVRChatContentInfo again." : res.Error;
                yield break;
            }

            yield return isAvatar ? DescribeAvatarDetail(res.Value) : DescribeWorldDetail(res.Value);
        }

        // ─── Upload ───

        [AgentTool("Build and publish an avatar to VRChat (SDK 'Build & Publish'). Visibility defaults to PRIVATE. " +
            "Private uploads require the private avatar upload switch in MCP Settings. " +
            "visibility='public' requires confirmPublic=true (set it only after the human user explicitly approved, e.g. via AskUser) AND a native dialog the user must accept. " +
            "NEW avatars (PipelineManager has no blueprint ID) require contentName and thumbnailPath (png/jpg, cropped to 800x600 by the SDK). " +
            "Updates keep the existing name/description/tags/visibility unless overridden; thumbnailPath is optional. " +
            "tags: comma separated; plain words get the author_tag_ prefix automatically. " +
            "The SDK Control Panel opens automatically and the SDK may show its copyright-agreement dialog once per session. " +
            "Refuses to run in batch mode (the consent dialogs cannot be shown there). " +
            "Starts the build+upload as a job and returns a jobId at once; read the outcome with GetVRChatAvatarUploadResult(jobId, waitSeconds:50), " +
            "calling again until succeeded, failed or lost. " +
            "Only one VRChat upload (avatar or world) at a time: a call while one runs returns the running jobId and starts nothing. " +
            "timeoutSeconds bounds the whole job (60..7200), not this call. " +
            "Requires a Windows / Android / iOS build target and an avatar that is active in the hierarchy.",
            Category = "VRChat Publishing", Risk = ToolRisk.Dangerous)]
        public static IEnumerator UploadVRChatAvatar(
            string avatarRootName,
            string contentName = "",
            string description = "",
            string tags = "",
            string visibility = "",
            string thumbnailPath = "",
            bool confirmPublic = false,
            int timeoutSeconds = 1800)
            => StartAvatarUpload(avatarRootName, contentName, description, tags, visibility, thumbnailPath,
                confirmPublic, timeoutSeconds, false, null);

        [AgentTool("Upload a PRIVATE test avatar to the signed-in VRChat account for multiplayer testing. " +
            "Requires the user's private upload toggle in MCP Settings. For a new avatar use an unlinked active root, " +
            "contentName and thumbnailPath (PNG/JPG). To replace your existing private test avatar, supply its " +
            "exact blueprint ID as expectedAvatarId. SDK copyright prompts need user action unless auto-consent is enabled. " +
            "Poll GetVRChatAvatarUploadResult(jobId, waitSeconds:50).",
            Category = "VRChat Publishing", Risk = ToolRisk.Caution, RiskExplicit = true)]
        public static IEnumerator UploadPrivateVRChatAvatar(string avatarRootName, string contentName = "",
            string thumbnailPath = "", string expectedAvatarId = "", string description = "", string tags = "",
            int timeoutSeconds = 1800)
            => StartAvatarUpload(avatarRootName, contentName, description, tags, "private", thumbnailPath,
                false, timeoutSeconds, true, expectedAvatarId);

        private static IEnumerator StartAvatarUpload(string avatarRootName, string contentName, string description,
            string tags, string visibility, string thumbnailPath, bool confirmPublic, int timeoutSeconds,
            bool privateOnly, string expectedAvatarId)
        {
            if ((privateOnly || string.Equals(visibility?.Trim(), "private", StringComparison.OrdinalIgnoreCase))
                && !AgentSettings.MCPAllowPrivateAvatarUpload)
            {
                yield return "Error: " + PrivateAvatarUpload.Disabled;
                yield break;
            }

            // Single flight first (#33): a caller whose previous call was abandoned by its MCP client
            // must get the running job back, never a second upload of the same avatar.
            var running = FindRunningUpload();
            if (running != null)
            {
                yield return DescribeAlreadyRunning(running, avatarRootName, requestedWorld: false);
                yield break;
            }
            string buildTest = VRChatBuildTestTools.DescribeRunningForEditorState();
            if (buildTest != null)
            {
                yield return $"Error: a VRChat Build & Test is running ({buildTest}). " +
                             "Wait for GetVRChatBuildTestResult to report it finished, then upload.";
                yield break;
            }

            string interactive = RequireInteractiveSession();
            if (interactive != null) { yield return interactive; yield break; }

            var builderInterface = VRChatTools.FindVrcType(AvatarBuilderInterfaceName);
            var avatarType = VRChatTools.FindVrcType(VrcAvatarTypeName);
            var pmType = VRChatTools.FindVrcType(PipelineManagerTypeName);
            if (builderInterface == null || avatarType == null || pmType == null)
            {
                yield return "Error: VRChat Avatars SDK not found. Ensure com.vrchat.avatars is installed.";
                yield break;
            }

            string guard = RequireSdkAndLogin(out var apiUserType);
            if (guard != null) { yield return guard; yield break; }

            object currentUser = GetStaticProp(apiUserType, "CurrentUser");
            if (!(GetProp(currentUser, "canPublishAvatars") is bool canPublish && canPublish))
            {
                yield return "Error: This VRChat account is not allowed to publish avatars yet (trust rank too low, or user info not loaded).";
                yield break;
            }

            visibility = (visibility ?? "").Trim().ToLowerInvariant();
            if (visibility != "" && visibility != "private" && visibility != "public")
            {
                yield return "Error: visibility must be 'private' or 'public' (or omitted to keep the current value).";
                yield break;
            }

            // The SDK checks the build target only after it has switched its state to Building (and
            // then leaves the panel stuck), so refuse up front, as StartVRChatBuildTest does.
            var buildTarget = EditorUserBuildSettings.activeBuildTarget;
            if (buildTarget != BuildTarget.StandaloneWindows && buildTarget != BuildTarget.StandaloneWindows64
                && buildTarget != BuildTarget.Android && buildTarget != BuildTarget.iOS)
            {
                yield return $"Error: the VRChat SDK builds avatars only for Windows, Android and iOS build targets; the active target is {buildTarget}.";
                yield break;
            }

            var go = MeshAnalysisTools.FindGameObject(avatarRootName);
            if (go == null) { yield return $"Error: GameObject '{avatarRootName}' not found."; yield break; }
            if (VRChatTools.FindAvatarDescriptor(avatarRootName) == null)
            {
                yield return $"Error: No VRCAvatarDescriptor found on '{avatarRootName}'.";
                yield break;
            }
            // The SDK rejects a disabled avatar only in its validation pass, after the whole export.
            if (!go.activeInHierarchy)
            {
                yield return $"Error: '{avatarRootName}' is disabled in the scene hierarchy. The VRChat SDK refuses to build a disabled avatar, " +
                             "but only after the whole export has run. Enable it first (and disable it again afterwards if it should stay hidden).";
                yield break;
            }

            string note = null;
            var pm = go.GetComponent(pmType);
            if (pm == null)
            {
                if (visibility == "" && !AgentSettings.MCPAllowPrivateAvatarUpload)
                {
                    yield return "Error: " + PrivateAvatarUpload.Disabled;
                    yield break;
                }
                pm = Undo.AddComponent(go, pmType);
                note = "a PipelineManager was added to the avatar root (the SDK refuses to build without one).";
            }
            var blueprintField = pmType.GetField("blueprintId");
            if (privateOnly && (pm == null || blueprintField?.FieldType != typeof(string)))
            {
                yield return "Error: Cannot verify the avatar blueprint ID.";
                yield break;
            }
            string blueprintId = blueprintField?.GetValue(pm) as string ?? "";
            bool isNew = string.IsNullOrWhiteSpace(blueprintId);

            if (privateOnly)
            {
                string error = PrivateAvatarUpload.CheckTarget(AgentSettings.MCPAllowPrivateAvatarUpload, expectedAvatarId, blueprintId);
                if (error != null) { yield return "Error: " + error; yield break; }
            }

            string resolvedThumbnail = null;
            if (!string.IsNullOrWhiteSpace(thumbnailPath))
            {
                resolvedThumbnail = ResolveProjectFile(thumbnailPath);
                if (resolvedThumbnail == null)
                {
                    yield return $"Error: Thumbnail file not found: '{thumbnailPath}'.";
                    yield break;
                }
            }

            if (isNew)
            {
                // Validate up front: the SDK only rejects a missing thumbnail AFTER reserving
                // the avatar record and building, which would leave an orphan record behind.
                if (string.IsNullOrWhiteSpace(contentName))
                {
                    yield return "Error: contentName is required when uploading a NEW avatar (no blueprint ID yet).";
                    yield break;
                }
                if (resolvedThumbnail == null)
                {
                    yield return "Error: thumbnailPath is required when uploading a NEW avatar (the VRChat API needs a thumbnail image).";
                    yield break;
                }
            }

            object avatarData;
            string previousStatus = null;
            if (isNew)
            {
                avatarData = Activator.CreateInstance(avatarType);
                SetProp(avatarData, "Name", contentName.Trim());
                SetProp(avatarData, "Description", description ?? "");
                SetProp(avatarData, "Tags", ParseTags(tags));
                SetProp(avatarData, "ReleaseStatus", visibility == "" ? "private" : visibility);
            }
            else
            {
                // Update path: start from the remote record so untouched fields keep their
                // values, and so the SDK's ContentInfoEqual never sees null Name/Tags.
                // Bounded tighter than other API calls so this start call stays inside the
                // MCP client's patience (#33).
                var fetch = new TaskResult();
                var fetchDrive = InvokeApiTask("GetAvatar", new object[] { blueprintId, true, CancellationToken.None }, fetch,
                    UploadStartApiTimeoutSeconds);
                while (fetchDrive.MoveNext()) yield return fetchDrive.Current;
                if (fetch.Error != null)
                {
                    yield return fetch.Error +
                        $"\nHint: PipelineManager.blueprintId is '{blueprintId}'. If that avatar was deleted on VRChat, clear the blueprint ID to upload as a new avatar.";
                    yield break;
                }
                avatarData = fetch.Value;
                previousStatus = GetProp(avatarData, "ReleaseStatus") as string;
                if (privateOnly)
                {
                    string error = PrivateAvatarUpload.CheckRemote(expectedAvatarId, GetProp(avatarData, "ID") as string,
                        previousStatus, GetProp(avatarData, "AuthorId") as string, GetProp(currentUser, "id") as string);
                    if (error != null) { yield return "Error: " + error; yield break; }
                }
                if (!string.IsNullOrWhiteSpace(contentName)) SetProp(avatarData, "Name", contentName.Trim());
                if (!string.IsNullOrWhiteSpace(description)) SetProp(avatarData, "Description", description);
                if (!string.IsNullOrWhiteSpace(tags)) SetProp(avatarData, "Tags", ParseTags(tags));
                if (visibility != "") SetProp(avatarData, "ReleaseStatus", visibility);
                if (GetProp(avatarData, "Description") == null) SetProp(avatarData, "Description", "");
                if (GetProp(avatarData, "Tags") == null) SetProp(avatarData, "Tags", new List<string>());
            }

            string finalStatus = GetProp(avatarData, "ReleaseStatus") as string;
            if (privateOnly && finalStatus != "private")
            {
                yield return "Error: Could not verify private visibility in the SDK.";
                yield break;
            }
            finalStatus ??= "private";
            if (finalStatus == "private" && !AgentSettings.MCPAllowPrivateAvatarUpload)
            {
                yield return "Error: " + PrivateAvatarUpload.Disabled;
                yield break;
            }
            bool becomesPublic = finalStatus == "public" && (isNew || previousStatus != "public");
            if (becomesPublic)
            {
                // Consent belongs to the request that asked for it: the dialog stays in this call,
                // and no job exists unless the human approved.
                string gateError = GatePublicRelease("avatar", GetProp(avatarData, "Name") as string ?? avatarRootName, confirmPublic);
                if (gateError != null) { yield return gateError; yield break; }
            }

            string openError = EnsureControlPanelOpen();
            if (openError != null) { yield return openError; yield break; }

            // The panel registers its builders while building its UI, one tick after GetWindow at
            // the earliest and a few more on a cold open (same wait as StartVRChatBuildTest).
            object builder = null;
            string builderError = null;
            var waitForBuilder = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                yield return null;
                try { builder = GetSdkBuilder(builderInterface, out builderError); }
                catch (Exception e) { builder = null; builderError = $"Error: TryGetBuilder failed: {Describe(e)}"; }
                if (builder != null || waitForBuilder.Elapsed.TotalSeconds > 5) break;
            }
            if (builder == null)
            {
                yield return (builderError ?? "Error: Could not acquire the VRChat avatar builder from the SDK Control Panel.") +
                             "\nThe SDK creates its avatar builder on the panel's Builder tab, and only while logged in. " +
                             "Run CheckVRChatAuthentication (it can restore a saved session), then retry.";
                yield break;
            }

            MethodInfo buildAndUpload = null;
            foreach (var m in builderInterface.GetMethods())
            {
                if (m.Name != "BuildAndUpload") continue;
                var ps = m.GetParameters();
                // Pick the (GameObject, VRCAvatar, string, CancellationToken) overload explicitly —
                // a second overload takes per-platform override options.
                if (ps.Length == 4 && ps[0].ParameterType == typeof(GameObject) && ps[1].ParameterType == avatarType)
                {
                    buildAndUpload = m;
                    break;
                }
            }
            if (buildAndUpload == null || !typeof(Task).IsAssignableFrom(buildAndUpload.ReturnType))
            {
                yield return "Error: IVRCSdkAvatarBuilderApi.BuildAndUpload(GameObject, VRCAvatar, string, CancellationToken) not found (VRChat SDK version mismatch?).";
                yield break;
            }

            // The SDK's own state is the only sign of a build/upload this tool did not start (the
            // Control Panel, or a job of ours whose timeout grace ran out while the SDK kept going).
            var buildStateProp = builder.GetType().GetProperty("BuildState");
            var uploadStateProp = builder.GetType().GetProperty("UploadState");
            string sdkBuildState = SafePropToString(buildStateProp, builder);
            string sdkUploadState = SafePropToString(uploadStateProp, builder);
            if (sdkBuildState == "Building" || sdkUploadState == "Uploading")
            {
                yield return $"Error: the VRChat SDK is already building/uploading (Control Panel or another tool; BuildState={sdkBuildState}, " +
                             $"UploadState={sdkUploadState}). Nothing was started. Wait for it to finish, then check " +
                             "ListVRChatUploadedContent / GetVRChatContentInfo before uploading again.";
                yield break;
            }

            // This call yielded while it fetched and waited for the builder; another start may
            // have registered meanwhile.
            var raced = FindRunningUpload();
            if (raced != null)
            {
                yield return DescribeAlreadyRunning(raced, avatarRootName, requestedWorld: false);
                yield break;
            }
            buildTest = VRChatBuildTestTools.DescribeRunningForEditorState();
            if (buildTest != null)
            {
                yield return $"Error: a VRChat Build & Test is running ({buildTest}). " +
                             "Wait for GetVRChatBuildTestResult to report it finished, then upload.";
                yield break;
            }

            var job = new UploadJob
            {
                Id = AvatarJobPrefix + Guid.NewGuid().ToString("N").Substring(0, 8),
                IsWorld = false,
                PrivateTest = privateOnly,
                Subject = AvatarAnatomyTools.GetHierarchyPathInternal(go),
                ContentName = GetProp(avatarData, "Name") as string ?? avatarRootName,
                IsNew = isNew,
                BlueprintIdBefore = blueprintId,
                FinalStatus = finalStatus,
                PreviousStatus = previousStatus,
                StartedUtc = DateTime.UtcNow,
                TimeoutSeconds = Mathf.Clamp(timeoutSeconds, 60, 7200),
                Note = note,
                Builder = builder,
                StartSdk = token =>
                {
                    // The job starts several ticks later. Recheck consent and the scene binding after all waits.
                    if (finalStatus == "private" && !AgentSettings.MCPAllowPrivateAvatarUpload)
                        throw new InvalidOperationException(PrivateAvatarUpload.Disabled);
                    if (privateOnly && (string.IsNullOrEmpty(CurrentAccountId()) || CurrentAccountId() != GetProp(currentUser, "id") as string))
                        throw new InvalidOperationException("VRChat account changed before upload.");
                    if (privateOnly && (pm == null || go.GetComponent(pmType) != pm ||
                        (blueprintField.GetValue(pm) as string ?? "") != blueprintId))
                        throw new InvalidOperationException("Avatar blueprint changed before upload.");
                    return (Task)buildAndUpload.Invoke(builder, new object[] { go, avatarData, resolvedThumbnail, token });
                },
                BuildStateProp = buildStateProp,
                UploadStateProp = uploadStateProp,
                Anchor = go,
                Pm = pm,
                BlueprintField = blueprintField,
                Cts = new CancellationTokenSource(),
                TicksLeft = UploadTicksBeforeBuild,
            };

            RegisterUpload(job);
            RememberUploadInSession(job.Id, UploadRunningRecord(job));
            Debug.Log($"[UnityAgent] VRChat avatar upload {job.Id} starting for '{job.Subject}' " +
                      $"({(isNew ? "new" : "update " + blueprintId)}, visibility {finalStatus}).");
            EnsureUploadDriver();

            var sb = new StringBuilder();
            sb.AppendLine($"jobId: {job.Id}");
            sb.AppendLine($"avatar: {job.Subject}");
            sb.AppendLine($"kind: {(isNew ? "new" : $"update ({blueprintId})")}");
            sb.AppendLine($"visibility: {finalStatus}");
            sb.AppendLine("state: starting (the SDK build begins a few editor ticks after this reply)");
            if (note != null) sb.AppendLine($"note: {note}");
            sb.AppendLine($"Poll with GetVRChatAvatarUploadResult(jobId:'{job.Id}', waitSeconds:50) until state is succeeded, failed or lost.");
            sb.AppendLine("Do NOT retry the avatar upload: while this upload runs it returns this jobId instead of starting a second upload.");
            sb.Append("The SDK holds the main thread during the build; GetVRChatAvatarUploadResult and GetEditorState keep answering.");
            yield return sb.ToString();
        }

        [AgentTool(@"Read the outcome of an UploadVRChatAvatar or UploadPrivateVRChatAvatar job.

state: starting / building / uploading / running / finishing / cancelling / succeeded / failed / lost.
  starting..cancelling  still running: call again. Reports elapsed time, the SDK's build and upload
                        state, its latest build progress message and upload status. If a modal window
                        is up it is named here, because a dialog waiting for an answer (the SDK's
                        copyright agreement, a validation question) stops the upload.
  succeeded             the same summary UploadVRChatAvatar used to return, and the blueprintId.
  failed                the SDK's error. Check GetVRChatContentInfo before uploading again.
  lost                  a domain reload interrupted the upload; the avatar may or may not have been
                        uploaded. Check ListVRChatUploadedContent / GetVRChatContentInfo first.

This is answered off the main thread, so it works while the SDK build holds the main thread.

waitSeconds: wait up to this long for the upload to finish before answering (default 0 = answer now).
  Capped at 50 s: MCP clients commonly give up on a call after 60 s, and a reply that arrives later is
  thrown away. A build plus upload usually takes minutes, so call again with waitSeconds:50 until the
  state is succeeded, failed or lost. A capped value is reported on a 'note:' line.
jobId: omit for the most recent avatar upload.

After a domain reload the in-memory job is gone. The answer then comes from the editor-session
record: the recorded outcome if the upload had finished, or state 'lost' if the reload interrupted it.",
            Category = "VRChat Publishing")]
        public static IEnumerator GetVRChatAvatarUploadResult(string jobId = "", int waitSeconds = 0)
            => ReadUploadResult(jobId, waitSeconds, world: false);

        [AgentTool(@"Read the outcome of an UploadVRChatWorld job.

state: starting / building / uploading / running / finishing / cancelling / succeeded / failed / lost.
  starting..cancelling  still running: call again. Reports elapsed time, the SDK's build and upload
                        state, its latest build progress message and upload status. If a modal window
                        is up it is named here, because a dialog waiting for an answer (the SDK's
                        copyright agreement, a validation question) stops the upload. 'finishing'
                        also covers the Community Labs submission / unpublish that follows the upload.
  succeeded             the same summary UploadVRChatWorld used to return, and the world ID.
  failed                the SDK's error. Check GetVRChatContentInfo before uploading again.
  lost                  a domain reload interrupted the upload; the world may or may not have been
                        uploaded. Check ListVRChatUploadedContent('worlds') / GetVRChatContentInfo first.

This is answered off the main thread, so it works while the SDK build holds the main thread.

waitSeconds: wait up to this long for the upload to finish before answering (default 0 = answer now).
  Capped at 50 s: MCP clients commonly give up on a call after 60 s, and a reply that arrives later is
  thrown away. A build plus upload usually takes minutes, so call again with waitSeconds:50 until the
  state is succeeded, failed or lost. A capped value is reported on a 'note:' line.
jobId: omit for the most recent world upload.

After a domain reload the in-memory job is gone. The answer then comes from the editor-session
record: the recorded outcome if the upload had finished, or state 'lost' if the reload interrupted it.",
            Category = "VRChat Publishing")]
        public static IEnumerator GetVRChatWorldUploadResult(string jobId = "", int waitSeconds = 0)
            => ReadUploadResult(jobId, waitSeconds, world: true);

        /// <summary>The main-thread path of both result tools (the MCP path is MatchUploadOffMainThread).</summary>
        private static IEnumerator ReadUploadResult(string jobId, int waitSeconds, bool world)
        {
            var job = FindUploadJob(jobId, world);
            if (job == null)
            {
                yield return DescribeUploadFromSession(jobId, world);
                yield break;
            }

            int wait = EditorStateTools.ClampClientWait(waitSeconds, "waitSeconds", UploadContinueHint(job.IsWorld), out string note);
            double deadline = EditorApplication.timeSinceStartup + wait;
            while (true)
            {
                // Don't leave a finished task for the driver's next tick when the answer is wanted now.
                // A world job with a visibility change still has API calls to make; the driver does those.
                if (!IsUploadFinished(job) && UploadTaskCompleted(job) && !job.HasPostStep) FinishUpload(job, null);
                if (IsUploadFinished(job) || EditorApplication.timeSinceStartup >= deadline) break;
                yield return null;
            }
            string text = DescribeUpload(job);
            yield return note == null ? text : text + "\n" + note;
        }

        [AgentTool("Build and publish the currently open world scene to VRChat. Worlds always upload as PRIVATE first (VRChat rule); " +
            "visibility='public' additionally submits the world to Community Labs after the upload and requires confirmPublic=true (set only after explicit user approval) plus a native dialog the user must accept. " +
            "NEW worlds (scene PipelineManager has no blueprint ID) require contentName and thumbnailPath. " +
            "tags: comma separated; plain words get the author_tag_ prefix. capacity: 0 keeps the current/default value. " +
            "Requires com.vrchat.worlds, a scene containing exactly one VRC_SceneDescriptor/PipelineManager, and a logged-in SDK session. " +
            "Refuses to run in batch mode (the consent dialogs cannot be shown there). " +
            "Starts the build+upload as a job and returns a jobId at once; read the outcome with GetVRChatWorldUploadResult(jobId, waitSeconds:50), " +
            "calling again until succeeded, failed or lost. " +
            "Only one VRChat upload (avatar or world) at a time: a call while one runs returns the running jobId and starts nothing. " +
            "timeoutSeconds bounds the whole build+upload (60..7200), not this call.",
            Category = "VRChat Publishing", Risk = ToolRisk.Dangerous)]
        public static IEnumerator UploadVRChatWorld(
            string contentName = "",
            string description = "",
            string tags = "",
            string visibility = "",
            string thumbnailPath = "",
            int capacity = 0,
            bool confirmPublic = false,
            int timeoutSeconds = 1800)
        {
            // Single flight first (#33), as UploadVRChatAvatar: a caller whose previous call was
            // abandoned by its MCP client must get the running job back, never a second upload.
            var running = FindRunningUpload();
            if (running != null)
            {
                yield return DescribeAlreadyRunning(running, null, requestedWorld: true);
                yield break;
            }
            string buildTest = VRChatBuildTestTools.DescribeRunningForEditorState();
            if (buildTest != null)
            {
                yield return $"Error: a VRChat Build & Test is running ({buildTest}). " +
                             "Wait for GetVRChatBuildTestResult to report it finished, then upload.";
                yield break;
            }

            string interactive = RequireInteractiveSession();
            if (interactive != null) { yield return interactive; yield break; }

            var builderInterface = VRChatTools.FindVrcType(WorldBuilderInterfaceName);
            var worldType = VRChatTools.FindVrcType(VrcWorldTypeName);
            var pmType = VRChatTools.FindVrcType(PipelineManagerTypeName);
            if (builderInterface == null || worldType == null || pmType == null)
            {
                yield return "Error: VRChat Worlds SDK not found. Ensure com.vrchat.worlds is installed (this looks like an avatar-only project).";
                yield break;
            }

            string guard = RequireSdkAndLogin(out var apiUserType);
            if (guard != null) { yield return guard; yield break; }

            object currentUser = GetStaticProp(apiUserType, "CurrentUser");
            if (!(GetProp(currentUser, "canPublishWorlds") is bool canPublish && canPublish))
            {
                yield return "Error: This VRChat account is not allowed to publish worlds yet (trust rank too low, or user info not loaded).";
                yield break;
            }

            visibility = (visibility ?? "").Trim().ToLowerInvariant();
            if (visibility != "" && visibility != "private" && visibility != "public")
            {
                yield return "Error: visibility must be 'private' or 'public' (or omitted to keep the current state).";
                yield break;
            }

            // Include inactive objects: the SDK's own pipeline (Tools.FindSceneObjectsOfTypeAll)
            // accepts a descriptor on an inactive GameObject.
            var descriptorType = VRChatTools.FindVrcType(SceneDescriptorTypeName);
            if (descriptorType == null || UnityEngine.Object.FindObjectsByType(descriptorType, FindObjectsInactive.Include, FindObjectsSortMode.None).Length == 0)
            {
                yield return "Error: The open scene has no VRC_SceneDescriptor. Open the world scene before uploading.";
                yield break;
            }
            var pms = UnityEngine.Object.FindObjectsByType(pmType, FindObjectsInactive.Include, FindObjectsSortMode.None);
            if (pms.Length == 0)
            {
                yield return "Error: The scene has no PipelineManager (it is normally added together with VRC_SceneDescriptor).";
                yield break;
            }
            if (pms.Length > 1)
            {
                yield return $"Error: The scene has {pms.Length} PipelineManager components — the VRChat SDK requires exactly one. Remove the extras.";
                yield break;
            }
            var pm = pms[0];
            var blueprintField = pmType.GetField("blueprintId");
            string blueprintId = blueprintField?.GetValue(pm) as string ?? "";
            bool isNew = string.IsNullOrWhiteSpace(blueprintId);

            string resolvedThumbnail = null;
            if (!string.IsNullOrWhiteSpace(thumbnailPath))
            {
                resolvedThumbnail = ResolveProjectFile(thumbnailPath);
                if (resolvedThumbnail == null)
                {
                    yield return $"Error: Thumbnail file not found: '{thumbnailPath}'.";
                    yield break;
                }
            }

            if (isNew)
            {
                if (string.IsNullOrWhiteSpace(contentName))
                {
                    yield return "Error: contentName is required when uploading a NEW world (no blueprint ID yet).";
                    yield break;
                }
                if (resolvedThumbnail == null)
                {
                    yield return "Error: thumbnailPath is required when uploading a NEW world.";
                    yield break;
                }
            }

            object worldData;
            string previousStatus = null;
            if (isNew)
            {
                worldData = Activator.CreateInstance(worldType);
                SetProp(worldData, "Name", contentName.Trim());
                SetProp(worldData, "Description", description ?? "");
                SetProp(worldData, "Tags", ParseTags(tags));
                SetProp(worldData, "Capacity", capacity > 0 ? capacity : 32);
                SetProp(worldData, "RecommendedCapacity", Mathf.Min(16, capacity > 0 ? capacity : 16));
                SetProp(worldData, "ReleaseStatus", "private");
            }
            else
            {
                // Bounded tighter than other API calls so this start call stays inside the MCP
                // client's patience (#33).
                var fetch = new TaskResult();
                var fetchDrive = InvokeApiTask("GetWorld", new object[] { blueprintId, true, CancellationToken.None }, fetch,
                    UploadStartApiTimeoutSeconds);
                while (fetchDrive.MoveNext()) yield return fetchDrive.Current;
                if (fetch.Error != null)
                {
                    yield return fetch.Error +
                        $"\nHint: the scene PipelineManager.blueprintId is '{blueprintId}'. If that world was deleted on VRChat, clear the blueprint ID to upload as a new world.";
                    yield break;
                }
                worldData = fetch.Value;
                previousStatus = GetProp(worldData, "ReleaseStatus") as string;
                if (!string.IsNullOrWhiteSpace(contentName)) SetProp(worldData, "Name", contentName.Trim());
                if (!string.IsNullOrWhiteSpace(description)) SetProp(worldData, "Description", description);
                if (!string.IsNullOrWhiteSpace(tags)) SetProp(worldData, "Tags", ParseTags(tags));
                if (capacity > 0) SetProp(worldData, "Capacity", capacity);
                if (GetProp(worldData, "Description") == null) SetProp(worldData, "Description", "");
                if (GetProp(worldData, "Tags") == null) SetProp(worldData, "Tags", new List<string>());
            }

            // Worlds cannot be made public through the upload itself — public means
            // submitting to Community Labs via a separate endpoint after the upload.
            bool wantPublic = visibility == "public" && previousStatus != "public";
            bool wantUnpublish = visibility == "private" && previousStatus == "public";
            if (wantPublic)
            {
                // Consent belongs to the request that asked for it: the dialog stays in this call,
                // and no job exists unless the human approved.
                string gateError = GatePublicRelease("world", GetProp(worldData, "Name") as string ?? "(world)", confirmPublic);
                if (gateError != null) { yield return gateError; yield break; }
            }

            string openError = EnsureControlPanelOpen();
            if (openError != null) { yield return openError; yield break; }

            // The panel registers its builders while building its UI, one tick after GetWindow at
            // the earliest and a few more on a cold open (same wait as UploadVRChatAvatar).
            object builder = null;
            string builderError = null;
            var waitForBuilder = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                yield return null;
                try { builder = GetSdkBuilder(builderInterface, out builderError); }
                catch (Exception e) { builder = null; builderError = $"Error: TryGetBuilder failed: {Describe(e)}"; }
                if (builder != null || waitForBuilder.Elapsed.TotalSeconds > 5) break;
            }
            if (builder == null)
            {
                yield return (builderError ?? "Error: Could not acquire the VRChat world builder from the SDK Control Panel.") +
                             "\nThe SDK creates its world builder on the panel's Builder tab, and only while logged in. " +
                             "Run CheckVRChatAuthentication (it can restore a saved session), then retry.";
                yield break;
            }

            MethodInfo buildAndUpload = null;
            foreach (var m in builderInterface.GetMethods())
            {
                if (m.Name != "BuildAndUpload") continue;
                var ps = m.GetParameters();
                // Pick (VRCWorld, string thumbnailPath, CancellationToken); the 4-parameter
                // overload has an extra signature argument the SDK ignores anyway.
                if (ps.Length == 3 && ps[0].ParameterType == worldType && ps[1].ParameterType == typeof(string))
                {
                    buildAndUpload = m;
                    break;
                }
            }
            if (buildAndUpload == null || !typeof(Task).IsAssignableFrom(buildAndUpload.ReturnType))
            {
                yield return "Error: IVRCSdkWorldBuilderApi.BuildAndUpload(VRCWorld, string, CancellationToken) not found (VRChat SDK version mismatch?).";
                yield break;
            }

            // The SDK's own state is the only sign of a build/upload this tool did not start.
            var buildStateProp = builder.GetType().GetProperty("BuildState");
            var uploadStateProp = builder.GetType().GetProperty("UploadState");
            string sdkBuildState = SafePropToString(buildStateProp, builder);
            string sdkUploadState = SafePropToString(uploadStateProp, builder);
            if (sdkBuildState == "Building" || sdkUploadState == "Uploading")
            {
                yield return $"Error: the VRChat SDK is already building/uploading (Control Panel or another tool; BuildState={sdkBuildState}, " +
                             $"UploadState={sdkUploadState}). Nothing was started. Wait for it to finish, then check " +
                             "ListVRChatUploadedContent('worlds') / GetVRChatContentInfo before uploading again.";
                yield break;
            }

            // This call yielded while it fetched and waited for the builder; another start may
            // have registered meanwhile.
            var raced = FindRunningUpload();
            if (raced != null)
            {
                yield return DescribeAlreadyRunning(raced, null, requestedWorld: true);
                yield break;
            }
            buildTest = VRChatBuildTestTools.DescribeRunningForEditorState();
            if (buildTest != null)
            {
                yield return $"Error: a VRChat Build & Test is running ({buildTest}). " +
                             "Wait for GetVRChatBuildTestResult to report it finished, then upload.";
                yield break;
            }

            var pmComponent = pm as Component;
            var scene = pmComponent != null ? pmComponent.gameObject.scene : UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            string finalStatus = wantPublic ? "private, then submitted to Community Labs (public)"
                : wantUnpublish ? "private (unpublished after the upload)"
                : previousStatus ?? "private";
            var job = new UploadJob
            {
                Id = WorldJobPrefix + Guid.NewGuid().ToString("N").Substring(0, 8),
                IsWorld = true,
                Subject = string.IsNullOrEmpty(scene.path) ? scene.name : scene.path,
                ContentName = GetProp(worldData, "Name") as string ?? "(world)",
                IsNew = isNew,
                BlueprintIdBefore = blueprintId,
                FinalStatus = finalStatus,
                PreviousStatus = previousStatus,
                StartedUtc = DateTime.UtcNow,
                TimeoutSeconds = Mathf.Clamp(timeoutSeconds, 60, 7200),
                PublishAfter = wantPublic,
                UnpublishAfter = wantUnpublish,
                Builder = builder,
                StartSdk = token => (Task)buildAndUpload.Invoke(builder, new object[] { worldData, resolvedThumbnail, token }),
                BuildStateProp = buildStateProp,
                UploadStateProp = uploadStateProp,
                Anchor = pm,
                Pm = pmComponent,
                BlueprintField = blueprintField,
                Cts = new CancellationTokenSource(),
                TicksLeft = UploadTicksBeforeBuild,
            };

            RegisterUpload(job);
            RememberUploadInSession(job.Id, UploadRunningRecord(job));
            Debug.Log($"[UnityAgent] VRChat world upload {job.Id} starting for '{job.Subject}' " +
                      $"({(isNew ? "new" : "update " + blueprintId)}, visibility {finalStatus}).");
            EnsureUploadDriver();

            var sb = new StringBuilder();
            sb.AppendLine($"jobId: {job.Id}");
            sb.AppendLine($"world: {job.Subject}");
            sb.AppendLine($"kind: {(isNew ? "new" : $"update ({blueprintId})")}");
            sb.AppendLine($"visibility: {finalStatus}");
            sb.AppendLine("state: starting (the SDK build begins a few editor ticks after this reply)");
            sb.AppendLine($"Poll with GetVRChatWorldUploadResult(jobId:'{job.Id}', waitSeconds:50) until state is succeeded, failed or lost.");
            sb.AppendLine("Do NOT call UploadVRChatWorld again to retry: while this upload runs it returns this jobId instead of starting a second upload.");
            sb.Append("The SDK holds the main thread during the build; GetVRChatWorldUploadResult and GetEditorState keep answering.");
            yield return sb.ToString();
        }

        [AgentTool("Update metadata of already-uploaded VRChat content by ID (avtr_/wrld_) WITHOUT re-uploading: name, description, tags and visibility. " +
            "Making content public requires confirmPublic=true (set only after explicit user approval) plus a native dialog the user must accept. " +
            "For worlds, visibility='public' submits to Community Labs and 'private' unpublishes. " +
            "Omitted/empty parameters keep their current values. Requires a logged-in VRChat SDK session. " +
            "One call stays under 50 s: if the API is slow it stops before the next change and says what was applied; " +
            "after a timeout, check GetVRChatContentInfo before calling again.",
            Category = "VRChat Publishing")]
        public static IEnumerator UpdateVRChatContentInfo(
            string contentId,
            string contentName = "",
            string description = "",
            string tags = "",
            string visibility = "",
            bool confirmPublic = false)
        {
            contentId = (contentId ?? "").Trim();
            bool isAvatar = contentId.StartsWith("avtr_");
            bool isWorld = contentId.StartsWith("wrld_");
            if (!isAvatar && !isWorld)
            {
                yield return "Error: contentId must start with 'avtr_' (avatar) or 'wrld_' (world).";
                yield break;
            }

            visibility = (visibility ?? "").Trim().ToLowerInvariant();
            if (visibility != "" && visibility != "private" && visibility != "public")
            {
                yield return "Error: visibility must be 'private' or 'public' (or omitted).";
                yield break;
            }
            bool hasInfoChange = !string.IsNullOrWhiteSpace(contentName) || !string.IsNullOrWhiteSpace(description) || !string.IsNullOrWhiteSpace(tags);
            if (!hasInfoChange && visibility == "")
            {
                yield return "Error: Nothing to update — specify contentName, description, tags and/or visibility.";
                yield break;
            }

            string guard = RequireSdkAndLogin(out _);
            if (guard != null) { yield return guard; yield break; }

            // Up to four chained API calls (fetch, update, publish check, publish) share one client
            // budget (#33): a change that would start too late is not started, and a change that
            // timed out may still have been applied, so the caller checks before retrying.
            var budget = new CallBudget();
            const string OutOfTimeBeforeChange = "Error: this call ran out of time before applying the change (MCP clients give up at about 60 s; " +
                                                 "a slow API or a long wait on the confirmation dialog). Nothing was changed. Call UpdateVRChatContentInfo again.";
            string timedOutChange = $"The change may still have been applied: check GetVRChatContentInfo(contentId:'{contentId}') before calling UpdateVRChatContentInfo again.";

            var fetch = new TaskResult();
            var fetchDrive = InvokeApiTask(isAvatar ? "GetAvatar" : "GetWorld",
                new object[] { contentId, true, CancellationToken.None }, fetch, budget.NextCallSeconds);
            while (fetchDrive.MoveNext()) yield return fetchDrive.Current;
            if (fetch.Error != null)
            {
                yield return fetch.TimedOut ? fetch.Error + " Nothing was changed. Call UpdateVRChatContentInfo again." : fetch.Error;
                yield break;
            }

            object data = fetch.Value;
            string previousStatus = GetProp(data, "ReleaseStatus") as string;
            if (!string.IsNullOrWhiteSpace(contentName)) SetProp(data, "Name", contentName.Trim());
            if (!string.IsNullOrWhiteSpace(description)) SetProp(data, "Description", description);
            if (!string.IsNullOrWhiteSpace(tags)) SetProp(data, "Tags", ParseTags(tags));
            if (GetProp(data, "Description") == null) SetProp(data, "Description", "");
            if (GetProp(data, "Tags") == null) SetProp(data, "Tags", new List<string>());

            var summary = new StringBuilder();

            if (isAvatar)
            {
                if (visibility != "") SetProp(data, "ReleaseStatus", visibility);
                string finalStatus = GetProp(data, "ReleaseStatus") as string ?? "private";
                if (finalStatus == "public" && previousStatus != "public")
                {
                    string gateError = GatePublicRelease("avatar", GetProp(data, "Name") as string ?? contentId, confirmPublic);
                    if (gateError != null) { yield return gateError; yield break; }
                }

                if (budget.Exhausted) { yield return OutOfTimeBeforeChange; yield break; }
                var update = new TaskResult();
                var updateDrive = InvokeApiTask("UpdateAvatarInfo", new object[] { contentId, data, CancellationToken.None }, update,
                    budget.NextCallSeconds);
                while (updateDrive.MoveNext()) yield return updateDrive.Current;
                if (update.Error != null) { yield return update.TimedOut ? update.Error + " " + timedOutChange : update.Error; yield break; }

                summary.Append($"Success: Avatar '{GetProp(update.Value, "Name")}' ({contentId}) updated.");
                summary.Append($" Visibility: {GetProp(update.Value, "ReleaseStatus")}.");
            }
            else
            {
                // World metadata update never carries releaseStatus — public/private is a
                // separate Community Labs endpoint pair.
                // Evaluate the public gate BEFORE touching the server so a declined dialog
                // does not hide an already-applied metadata update.
                bool wantPublic = visibility == "public" && previousStatus != "public";
                if (wantPublic)
                {
                    string gateError = GatePublicRelease("world", GetProp(data, "Name") as string ?? contentId, confirmPublic);
                    if (gateError != null) { yield return gateError; yield break; }
                }

                if (hasInfoChange)
                {
                    if (budget.Exhausted) { yield return OutOfTimeBeforeChange; yield break; }
                    var update = new TaskResult();
                    var updateDrive = InvokeApiTask("UpdateWorldInfo", new object[] { contentId, data, CancellationToken.None }, update,
                        budget.NextCallSeconds);
                    while (updateDrive.MoveNext()) yield return updateDrive.Current;
                    if (update.Error != null) { yield return update.TimedOut ? update.Error + " " + timedOutChange : update.Error; yield break; }
                    summary.Append($"Success: World '{GetProp(update.Value, "Name")}' ({contentId}) updated.");
                }
                else
                {
                    summary.Append($"World '{GetProp(data, "Name")}' ({contentId}):");
                }

                if (wantPublic)
                {
                    var publish = new TaskResult();
                    var publishDrive = PublishWorldAfterUpload(contentId, publish, budget);
                    while (publishDrive.MoveNext()) yield return publishDrive.Current;
                    summary.Append(" " + (publish.Error ?? publish.Value as string));
                }
                else if (visibility == "private" && previousStatus == "public")
                {
                    var unpublish = new TaskResult();
                    var unpublishDrive = UnpublishWorld(contentId, unpublish, budget);
                    while (unpublishDrive.MoveNext()) yield return unpublishDrive.Current;
                    summary.Append(unpublish.Error != null
                        ? $" Warning: failed to unpublish: {unpublish.Error}"
                        : " The world was unpublished (back to private).");
                }
            }

            yield return summary.ToString();
        }

        // ─── upload jobs (#33) ───
        //
        // UploadVRChatAvatar and UploadVRChatWorld used to hold their MCP call open for the whole
        // build and upload. MCP clients give up on a call at about 60 s, while Unity kept building
        // and uploading; an agent that read the timeout as a failure and called again uploaded the
        // same content twice. An upload is now a job, like StartVRChatBuildTest: the start call
        // returns a jobId before the SDK is called, an EditorApplication.update driver runs it,
        // GetVRChatAvatarUploadResult / GetVRChatWorldUploadResult read it (off the main thread over
        // MCP, see ListenerThreadTools), and a second start while one runs (avatar or world) returns
        // the running jobId instead of uploading again.

        private const int MaxRetainedUploadJobs = 8;
        /// <summary>Editor ticks between the start call's reply and the SDK call (see VRChatBuildTestTools.TicksBeforeBuild).</summary>
        private const int UploadTicksBeforeBuild = 4;
        /// <summary>How long the job waits for the SDK to stop after its timeout cancelled it.</summary>
        private const int UploadCancelGraceSeconds = 15;
        /// <summary>The remote record fetch in the start call; shorter than ApiCallTimeoutSeconds so the call stays bounded.</summary>
        private const int UploadStartApiTimeoutSeconds = 25;
        private const string AvatarJobPrefix = "avatarupload-";
        private const string WorldJobPrefix = "worldupload-";

        private static string UploadContinueHint(bool world)
            => $"Call {ResultToolName(world)} again to keep waiting.";

        private static string ResultToolName(bool world) => world ? "GetVRChatWorldUploadResult" : "GetVRChatAvatarUploadResult";
        private static string UploadToolName(bool world) => world ? "UploadVRChatWorld" : "UploadVRChatAvatar";
        private static string KindLabel(bool world) => world ? "world" : "avatar";
        private static bool IsWorldJobId(string id) => id != null && id.StartsWith(WorldJobPrefix, StringComparison.Ordinal);

        // Statics die with the domain; SessionState does not. Same scheme as VRChatBuildTestTools:
        // the records are mirrored in memory so they can be read off the main thread.
        private const string UploadSessionIndexKey = "UnityAgent.VRChatUpload.Ids";
        private const string UploadSessionKeyPrefix = "UnityAgent.VRChatUpload.Job.";
        private const string UploadRunningTag = "running";
        private const string UploadFinalTag = "final";

        private sealed class UploadJob
        {
            // Set at start, read-only afterwards.
            public string Id;
            public bool IsWorld;
            public bool PrivateTest;
            public UnityEngine.UIElements.VisualElement ConsentSection;
            /// <summary>Hierarchy path of the avatar, or the world's scene path.</summary>
            public string Subject;
            public string ContentName;
            public bool IsNew;
            public string BlueprintIdBefore;
            public string FinalStatus;
            public string PreviousStatus;
            public DateTime StartedUtc;
            public int TimeoutSeconds;
            public string Note;
            /// <summary>World only: submit to Community Labs / unpublish once the upload succeeded.</summary>
            public bool PublishAfter;
            public bool UnpublishAfter;
            public bool HasPostStep => PublishAfter || UnpublishAfter;
            public readonly System.Diagnostics.Stopwatch Clock = new System.Diagnostics.Stopwatch();
            /// <summary>Its fields are volatile: the SDK's events write them, any thread reads them.</summary>
            public readonly UploadProgressTracker Progress = new UploadProgressTracker();

            // Main thread only.
            public object Builder;
            /// <summary>Calls the SDK's BuildAndUpload with the job's arguments.</summary>
            public Func<CancellationToken, Task> StartSdk;
            public PropertyInfo BuildStateProp;
            public PropertyInfo UploadStateProp;
            /// <summary>The avatar root, or the world's PipelineManager: gone when the content is.</summary>
            public UnityEngine.Object Anchor;
            public Component Pm;
            public FieldInfo BlueprintField;
            public CancellationTokenSource Cts;
            public int TicksLeft;
            public double Deadline;
            public double GraceDeadline;   // 0 until the timeout has cancelled the SDK task
            public IEnumerator PostStep;
            public TaskResult PostResult;
            public bool PostStarted;

            // Guarded by _uploadLock: written on the main thread, read from the MCP listener side.
            public Task Task;              // null until the SDK has been called
            public string BuildState;
            public string UploadState;
            public bool CancelRequested;
            public bool Finished;
            public bool Succeeded;
            public string Failure;
            public string FinalBlueprintId;
            public string Summary;
            public long ElapsedMs;
        }

        private static readonly object _uploadLock = new object();
        private static readonly List<UploadJob> _uploadJobs = new List<UploadJob>();                             // oldest first
        private static readonly List<string> _uploadSessionIds = new List<string>();                             // mirror of SessionState, oldest first
        private static readonly Dictionary<string, string> _uploadSessionRecords = new Dictionary<string, string>();
        private static bool _uploadDriverRegistered;                                                             // main thread only

        /// <summary>
        /// The GetVRChatAvatarUploadResult answer for the MCP listener side. Never needs the main
        /// thread: a job that is not in memory is looked up in the in-memory mirror of the session
        /// records. The returned work may wait up to waitSeconds (capped at 50 s), so it has to run
        /// on a thread that is allowed to block (see ListenerThreadTools).
        /// </summary>
        internal static Func<string> MatchAvatarUploadOffMainThread(string jobId, int waitSeconds)
            => MatchUploadOffMainThread(jobId, waitSeconds, world: false);

        /// <summary>The GetVRChatWorldUploadResult answer for the MCP listener side (see MatchAvatarUploadOffMainThread).</summary>
        internal static Func<string> MatchWorldUploadOffMainThread(string jobId, int waitSeconds)
            => MatchUploadOffMainThread(jobId, waitSeconds, world: true);

        private static Func<string> MatchUploadOffMainThread(string jobId, int waitSeconds, bool world)
        {
            var job = FindUploadJob(jobId, world);
            if (job == null)
                return () => DescribeUploadFromSession(jobId, world);

            int limitMs = EditorStateTools.ClampClientWait(waitSeconds, "waitSeconds", UploadContinueHint(job.IsWorld), out string note) * 1000;
            return () =>
            {
                var waited = System.Diagnostics.Stopwatch.StartNew();
                while (!IsUploadFinished(job) && waited.ElapsedMilliseconds < limitMs)
                    Thread.Sleep(250);
                string text = DescribeUpload(job);
                return note == null ? text : text + "\n" + note;
            };
        }

        /// <summary>One line for GetEditorState while a VRChat upload job (avatar or world) is active, else null. Safe off the main thread.</summary>
        internal static string DescribeUploadForEditorState()
        {
            lock (_uploadLock)
            {
                for (int i = _uploadJobs.Count - 1; i >= 0; i--)
                {
                    var job = _uploadJobs[i];
                    if (job.Finished) continue;
                    string subject = $"{KindLabel(job.IsWorld)} {job.Subject}";
                    if (job.Task == null) return $"{job.Id} starting for {subject} (the SDK is called within a few editor ticks)";
                    string progress = job.Progress.LastMessage;
                    return $"{job.Id} {UploadStateLocked(job)} for {job.Clock.ElapsedMilliseconds / 1000}s ({subject}" +
                           (progress != null ? $", last progress \"{OneLine(progress)}\")" : ")");
                }
            }
            return null;
        }

        // ─── upload job table ───

        /// <summary>An explicit id matches a job of either kind; an empty one means the latest job of the given kind.</summary>
        private static UploadJob FindUploadJob(string jobId, bool world)
        {
            string id = (jobId ?? "").Trim();
            lock (_uploadLock)
            {
                if (id.Length == 0)
                {
                    for (int i = _uploadJobs.Count - 1; i >= 0; i--)
                        if (_uploadJobs[i].IsWorld == world) return _uploadJobs[i];
                    return null;
                }
                foreach (var job in _uploadJobs)
                    if (job.Id == id) return job;
            }
            return null;
        }

        private static UploadJob FindRunningUpload()
        {
            lock (_uploadLock)
            {
                foreach (var job in _uploadJobs)
                    if (!job.Finished) return job;
            }
            return null;
        }

        private static bool IsUploadFinished(UploadJob job)
        {
            lock (_uploadLock) return job.Finished;
        }

        private static bool UploadTaskCompleted(UploadJob job)
        {
            lock (_uploadLock) return job.Task != null && job.Task.IsCompleted;
        }

        private static void RegisterUpload(UploadJob job)
        {
            lock (_uploadLock)
            {
                // Finished jobs only: dropping a running one would strand an upload nobody can observe.
                while (_uploadJobs.Count >= MaxRetainedUploadJobs)
                {
                    int oldest = _uploadJobs.FindIndex(j => j.Finished);
                    if (oldest < 0) break;
                    _uploadJobs.RemoveAt(oldest);
                }
                _uploadJobs.Add(job);
            }
        }

        /// <summary>
        /// The reply to a start call while an upload runs. Deliberately not "Error:"-prefixed: the
        /// caller should keep polling the returned jobId, not treat the call as failed and retry.
        /// Main thread (it resolves the requested avatar / the open scene to compare it).
        /// </summary>
        private static string DescribeAlreadyRunning(UploadJob running, string avatarRootName, bool requestedWorld)
        {
            string state;
            long seconds;
            lock (_uploadLock)
            {
                state = running.Task == null ? "starting" : UploadStateLocked(running);
                seconds = running.Clock.ElapsedMilliseconds / 1000;
            }
            string runningKind = KindLabel(running.IsWorld);
            var sb = new StringBuilder();
            sb.AppendLine($"jobId: {running.Id}");
            sb.AppendLine($"started: false — a VRChat {runningKind} upload is already running ({runningKind} {running.Subject}, {seconds}s so far, state {state}). " +
                          "No second upload was started.");
            if (running.IsWorld != requestedWorld)
            {
                sb.AppendLine($"Only one VRChat upload runs at a time. Start the {KindLabel(requestedWorld)} upload after this one finishes.");
            }
            else if (!requestedWorld)
            {
                GameObject requested = null;
                try { requested = MeshAnalysisTools.FindGameObject(avatarRootName); }
                catch { }
                string requestedPath = requested != null ? AvatarAnatomyTools.GetHierarchyPathInternal(requested) : null;
                if (requestedPath != running.Subject)
                    sb.AppendLine($"The requested avatar '{avatarRootName}' is not the one being uploaded. Start it after this upload finishes.");
            }
            else
            {
                var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
                string open = string.IsNullOrEmpty(scene.path) ? scene.name : scene.path;
                if (open != running.Subject)
                    sb.AppendLine($"The open scene '{open}' is not the one being uploaded. Upload it after this upload finishes.");
            }
            sb.Append($"Poll {ResultToolName(running.IsWorld)}(jobId:'{running.Id}', waitSeconds:50).");
            return sb.ToString();
        }

        // ─── upload driver (main thread) ───

        private static void EnsureUploadDriver()
        {
            if (_uploadDriverRegistered) return;
            EditorApplication.update += DriveUploads;
            _uploadDriverRegistered = true;
        }

        private static void DriveUploads()
        {
            List<UploadJob> active;
            lock (_uploadLock) active = _uploadJobs.FindAll(j => !j.Finished);

            foreach (var job in active)
            {
                try { StepUpload(job); }
                catch (Exception e)
                {
                    try { FinishUpload(job, "the upload driver failed: " + Describe(e)); }
                    catch (Exception again)
                    {
                        // Never leave a job that can neither run nor finish: it would block every later upload.
                        lock (_uploadLock)
                        {
                            job.Failure = "the upload driver failed: " + Describe(e);
                            job.Finished = true;
                        }
                        Debug.LogException(again);
                    }
                }
            }

            bool anyActive;
            lock (_uploadLock) anyActive = _uploadJobs.Exists(j => !j.Finished);
            if (!anyActive)
            {
                EditorApplication.update -= DriveUploads;
                _uploadDriverRegistered = false;
            }
        }

        private static void StepUpload(UploadJob job)
        {
            Task task;
            lock (_uploadLock) task = job.Task;

            if (task == null)
            {
                if (--job.TicksLeft > 0) return;
                BeginUpload(job);
                return;
            }

            SampleUploadStates(job);
            if (task.IsCompleted)
            {
                // A world's visibility change follows a successful upload. Its API calls run here,
                // a tick at a time, and a failure there is a warning on a successful upload: the
                // world is on VRChat, so the caller must not upload it again.
                if (!job.PostStarted && job.HasPostStep && task.Status == TaskStatus.RanToCompletion)
                {
                    job.PostStarted = true;
                    job.PostResult = new TaskResult();
                    string worldId = CurrentBlueprintId(job);
                    if (string.IsNullOrWhiteSpace(worldId))
                        job.PostResult.Error = "Warning: the SDK reported no world ID, so the visibility change was skipped. The world stays private.";
                    else
                        job.PostStep = job.PublishAfter
                            ? PublishWorldAfterUpload(worldId, job.PostResult, null)
                            : UnpublishWorld(worldId, job.PostResult, null);
                }
                if (job.PostStep != null)
                {
                    bool more;
                    try { more = job.PostStep.MoveNext(); }
                    catch (Exception e)
                    {
                        more = false;
                        job.PostResult.Error = "Warning: changing the world's visibility failed: " + Describe(e);
                    }
                    if (more) return;
                    job.PostStep = null;
                }
                FinishUpload(job, null);
                return;
            }

            double now = EditorApplication.timeSinceStartup;
            if (job.ConsentSection != null)
            {
                try
                {
                    if (now >= job.Deadline || job.GraceDeadline > 0 || job.BuildState == "Building" ||
                        job.UploadState == "Uploading" || job.Pm == null ||
                        (!job.IsNew && CurrentBlueprintId(job) != job.BlueprintIdBefore) ||
                        AvatarUploadConsent.TrySubmit(job.ConsentSection))
                        job.ConsentSection = null;
                }
                catch (Exception ex)
                {
                    job.ConsentSection = null;
                    Debug.LogWarning("[UnityAgent] Please answer the SDK copyright prompt manually. " + Describe(ex));
                }
            }
            if (job.GraceDeadline <= 0)
            {
                if (now > job.Deadline)
                {
                    try { job.Cts?.Cancel(); } catch { }
                    job.GraceDeadline = now + UploadCancelGraceSeconds;
                    lock (_uploadLock) job.CancelRequested = true;
                    Debug.LogWarning($"[UnityAgent] VRChat {KindLabel(job.IsWorld)} upload {job.Id} exceeded {job.TimeoutSeconds}s; cancellation requested.");
                }
            }
            else if (now > job.GraceDeadline)
            {
                FinishUpload(job, $"the build & upload did not finish within {job.TimeoutSeconds}s and cancellation was requested; " +
                                  "the SDK may still complete it. A copyright-agreement or validation dialog may have been waiting for input. " +
                                  "Check GetVRChatContentInfo / ListVRChatUploadedContent before uploading again.");
            }
        }

        private static void BeginUpload(UploadJob job)
        {
            // The content may be gone by now (deleted, scene closed); Unity's == covers a destroyed object.
            if (job.Anchor == null)
            {
                FinishUpload(job, job.IsWorld
                    ? "the world scene was closed before the build began."
                    : "the avatar was deleted or its scene was closed before the build began.");
                return;
            }

            job.Progress.Attach(job.Builder);
            job.Clock.Start();
            Task task = null;
            string startError = null;
            try
            {
                // Returns at the SDK's first await; the build itself runs on later ticks.
                if (job.PrivateTest) job.ConsentSection = AvatarUploadConsent.CaptureBuilder();
                task = job.StartSdk(job.Cts.Token);
            }
            catch (Exception e)
            {
                startError = "BuildAndUpload failed to start: " + Describe(e);
            }
            if (startError == null && task == null)
                startError = "BuildAndUpload did not return a task.";
            if (startError != null)
            {
                FinishUpload(job, startError);
                return;
            }
            job.Deadline = EditorApplication.timeSinceStartup + job.TimeoutSeconds;
            lock (_uploadLock) job.Task = task;
        }

        private static void SampleUploadStates(UploadJob job)
        {
            if (job.Builder == null) return;
            string build = SafePropToString(job.BuildStateProp, job.Builder);
            string upload = SafePropToString(job.UploadStateProp, job.Builder);
            lock (_uploadLock)
            {
                job.BuildState = build;
                job.UploadState = upload;
            }
        }

        /// <summary>The blueprint ID on the PipelineManager now (the SDK writes a new one), else the one at start.</summary>
        private static string CurrentBlueprintId(UploadJob job)
        {
            string id = null;
            try
            {
                if (job.Pm != null && job.BlueprintField != null) id = job.BlueprintField.GetValue(job.Pm) as string;
            }
            catch { }
            return string.IsNullOrWhiteSpace(id) ? job.BlueprintIdBefore : id;
        }

        private static void FinishUpload(UploadJob job, string failureOverride)
        {
            if (IsUploadFinished(job)) return;

            SampleUploadStates(job);
            job.Progress.Detach();
            job.Clock.Stop();

            Task task;
            bool cancelRequested;
            lock (_uploadLock)
            {
                task = job.Task;
                cancelRequested = job.CancelRequested;
            }

            // A cancel can race the final upload step: a task that still ran to a real outcome
            // reports that outcome, never "cancelled" (which would make the caller upload again).
            string failure = failureOverride;
            if (failure == null && task != null)
            {
                if (task.IsFaulted) failure = Describe(task.Exception);
                else if (task.IsCanceled)
                    failure = cancelRequested
                        ? $"the build & upload did not finish within {job.TimeoutSeconds}s and was cancelled. " +
                          "A copyright-agreement or validation dialog may have been waiting for input."
                        : "the build & upload was cancelled.";
            }
            if (failure == null && task == null) failure = "the SDK was never called.";

            string finalId = CurrentBlueprintId(job);

            string summary = null;
            if (failure == null)
            {
                var sb = new StringBuilder();
                if (job.IsWorld)
                {
                    sb.Append(job.IsNew
                        ? $"Success: NEW world '{job.ContentName}' uploaded to VRChat as PRIVATE. ID: {finalId}."
                        : $"Success: World '{job.ContentName}' ({finalId}) updated on VRChat.");
                    sb.Append($" Platform: {EditorUserBuildSettings.activeBuildTarget}.");
                    if (job.PostResult != null)
                    {
                        if (job.PublishAfter)
                            sb.Append(" " + (job.PostResult.Error ?? job.PostResult.Value as string));
                        else if (job.UnpublishAfter)
                            sb.Append(job.PostResult.Error != null
                                ? $" Warning: failed to unpublish: {job.PostResult.Error}"
                                : " The world was unpublished (back to private).");
                    }
                }
                else
                {
                    sb.Append(job.IsNew
                        ? $"Success: NEW avatar '{job.ContentName}' uploaded to VRChat. ID: {finalId}."
                        : $"Success: Avatar '{job.ContentName}' ({finalId}) updated on VRChat.");
                    sb.Append($" Visibility: {job.FinalStatus}.");
                    sb.Append($" Platform: {EditorUserBuildSettings.activeBuildTarget}.");
                    if (!job.IsNew && job.PreviousStatus == "public" && job.FinalStatus == "public")
                        sb.Append(" Note: this avatar is PUBLIC — the update is immediately visible to everyone.");
                }
                summary = sb.ToString();
            }

            // A task still running after the grace period may yet touch its token; leave that
            // source to the collector rather than dispose it under the SDK.
            if (task == null || task.IsCompleted)
            {
                try { job.Cts?.Dispose(); } catch { }
            }
            job.Cts = null;
            job.Builder = null;
            job.StartSdk = null;
            job.ConsentSection = null;
            job.Anchor = null;
            job.Pm = null;
            job.PostStep = null;

            lock (_uploadLock)
            {
                job.Succeeded = failure == null;
                job.Failure = failure;
                job.FinalBlueprintId = finalId;
                job.Summary = summary;
                job.ElapsedMs = job.Clock.ElapsedMilliseconds;
                job.Finished = true;
            }

            RememberUploadInSession(job.Id, UploadFinalTag + "\n" + DescribeUpload(job));
            string kind = KindLabel(job.IsWorld);
            if (job.Succeeded)
                Debug.Log($"[UnityAgent] VRChat {kind} upload {job.Id} succeeded after {job.ElapsedMs / 1000.0:F1}s: {summary}");
            else
                Debug.LogWarning($"[UnityAgent] VRChat {kind} upload {job.Id} FAILED after {job.ElapsedMs / 1000.0:F1}s ({job.Subject}): {failure}");
        }

        // ─── upload reporting ───

        /// <summary>Caller holds _uploadLock.</summary>
        private static string UploadStateLocked(UploadJob job)
        {
            if (job.Task == null) return "starting";
            if (job.Task.IsCompleted) return "finishing";
            if (job.CancelRequested) return "cancelling";
            if (job.UploadState == "Uploading") return "uploading";
            if (job.BuildState == "Building") return "building";
            return "running";
        }

        /// <summary>Touches no Unity API, so it serves the listener side as well as the main thread.</summary>
        private static string DescribeUpload(UploadJob job)
        {
            var sb = new StringBuilder();
            bool finished;
            string kind = KindLabel(job.IsWorld);
            lock (_uploadLock)
            {
                finished = job.Finished;
                sb.AppendLine($"jobId: {job.Id}");
                sb.AppendLine($"{kind}: {job.Subject}");
                sb.AppendLine($"kind: {(job.IsNew ? "new" : $"update ({job.BlueprintIdBefore})")}");
                sb.AppendLine($"visibility: {job.FinalStatus}");
                if (!finished)
                {
                    string state = UploadStateLocked(job);
                    switch (state)
                    {
                        case "starting":
                            sb.AppendLine("state: starting (the SDK build begins within a few editor ticks)");
                            break;
                        case "finishing":
                            sb.AppendLine(job.HasPostStep && job.Task.Status == TaskStatus.RanToCompletion
                                ? "state: finishing (the upload is done; the world's visibility is being changed, poll again)"
                                : "state: finishing (the SDK has returned; the outcome is being collected on the main thread, poll again)");
                            break;
                        case "cancelling":
                            sb.AppendLine($"state: cancelling (timeoutSeconds {job.TimeoutSeconds} passed; waiting up to {UploadCancelGraceSeconds}s for the SDK to stop)");
                            break;
                        default:
                            sb.AppendLine($"state: {state}");
                            break;
                    }
                    sb.AppendLine($"elapsedMs: {job.Clock.ElapsedMilliseconds}");
                    if (job.Task != null)
                        sb.AppendLine($"sdkBuildState: {job.BuildState ?? "(not sampled yet)"}, sdkUploadState: {job.UploadState ?? "(not sampled yet)"}");
                    sb.AppendLine($"buildProgress: {QuotedOrNone(job.Progress.BuildStatus)}");
                    sb.AppendLine($"uploadStatus: {QuotedOrNone(job.Progress.Status)}{PercentSuffix(job.Progress.Percentage)}");
                    sb.AppendLine($"Still running: call {ResultToolName(job.IsWorld)} again until the state is succeeded, failed or lost. " +
                                  $"Do NOT call {UploadToolName(job.IsWorld)} again while this runs.");
                }
                else
                {
                    sb.AppendLine(job.Succeeded ? "state: succeeded" : "state: failed");
                    sb.AppendLine($"elapsedMs: {job.ElapsedMs}");
                    if (job.Succeeded)
                    {
                        sb.AppendLine($"result: {job.Summary}");
                        sb.AppendLine($"blueprintId: {job.FinalBlueprintId}");
                    }
                    else
                    {
                        sb.AppendLine($"error: {job.Failure}");
                        sb.AppendLine($"buildProgress: {QuotedOrNone(job.Progress.BuildStatus)}");
                        sb.AppendLine($"uploadStatus: {QuotedOrNone(job.Progress.Status)}{PercentSuffix(job.Progress.Percentage)}");
                        sb.AppendLine(string.IsNullOrWhiteSpace(job.FinalBlueprintId)
                            ? $"Before uploading again, check ListVRChatUploadedContent('{kind}s'): part of the upload may have reached VRChat."
                            : $"Before uploading again, check GetVRChatContentInfo(contentId:'{job.FinalBlueprintId}'): part of the upload may have reached VRChat.");
                    }
                }
                if (job.Note != null) sb.AppendLine($"note: {job.Note}");
            }

            if (!finished && MainThreadWatchdog.TryGetModalWindow(out string modal, out _))
                sb.AppendLine($"modalWindow: {modal}. A progress bar is normal during a build; a question dialog (the SDK's copyright agreement, " +
                              "a validation prompt) stops the upload until answered (AnswerModalDialog(dryRun=true) shows what it says).");
            return sb.ToString().TrimEnd();
        }

        /// <summary>For ids that are not in memory. Reads only the in-memory mirror, so any thread may call it.</summary>
        private static string DescribeUploadFromSession(string jobId, bool world)
        {
            string id = (jobId ?? "").Trim();
            string record = "";
            var sb = new StringBuilder();
            lock (_uploadLock)
            {
                if (id.Length == 0)
                {
                    for (int i = _uploadSessionIds.Count - 1; i >= 0; i--)
                        if (IsWorldJobId(_uploadSessionIds[i]) == world) { id = _uploadSessionIds[i]; break; }
                }
                if (id.Length > 0 && _uploadSessionRecords.TryGetValue(id, out string r)) record = r;

                if (record.Length == 0)
                {
                    sb.Append(id.Length == 0
                        ? $"Error: no {KindLabel(world)} upload has been started in this editor session."
                        : $"Error: unknown jobId '{id}'. It was not started in this editor session (job ids do not carry over to a new session).");
                    if (_uploadJobs.Count > 0)
                    {
                        sb.Append("\nKnown jobs:");
                        foreach (var job in _uploadJobs)
                            sb.Append($"\n  {job.Id}  {(job.Finished ? (job.Succeeded ? "succeeded" : "failed") : "running")}  {KindLabel(job.IsWorld)} {job.Subject}");
                    }
                    return sb.ToString();
                }
            }

            if (record.StartsWith(UploadFinalTag + "\n", StringComparison.Ordinal))
                return "(recovered after a domain reload: this is the outcome recorded when the upload finished)\n" +
                       record.Substring(UploadFinalTag.Length + 1);

            bool isWorld = IsWorldJobId(id);
            string kind = KindLabel(isWorld);
            string[] parts = record.Split('\n');
            string subject = parts.Length > 1 ? parts[1] : "(unknown)";
            string started = parts.Length > 2 ? parts[2] : "(unknown)";
            string uploadKind = parts.Length > 3 ? parts[3] : "(unknown)";
            return $"jobId: {id}\n" +
                   $"{kind}: {subject}\n" +
                   $"kind: {uploadKind}\n" +
                   $"state: lost (a domain reload interrupted the upload, which started at {started} UTC; outcome unknown — the {kind} may or may not have been uploaded. " +
                   $"Check ListVRChatUploadedContent('{kind}s') / GetVRChatContentInfo before calling {UploadToolName(isWorld)} again)";
        }

        private static string UploadRunningRecord(UploadJob job)
            => $"{UploadRunningTag}\n{job.Subject}\n{job.StartedUtc:yyyy-MM-dd HH:mm:ss}\n" +
               (job.IsNew ? "new" : $"update ({job.BlueprintIdBefore})");

        /// <summary>Main thread only (SessionState). Keeps the in-memory mirror in step.</summary>
        private static void RememberUploadInSession(string id, string value)
        {
            SessionState.SetString(UploadSessionKeyPrefix + id, value);
            string erase = null;
            string index;
            lock (_uploadLock)
            {
                _uploadSessionRecords[id] = value;
                if (!_uploadSessionIds.Contains(id)) _uploadSessionIds.Add(id);
                if (_uploadSessionIds.Count > MaxRetainedUploadJobs)
                {
                    erase = _uploadSessionIds[0];
                    _uploadSessionIds.RemoveAt(0);
                    _uploadSessionRecords.Remove(erase);
                }
                index = string.Join(",", _uploadSessionIds);
            }
            if (erase != null) SessionState.EraseString(UploadSessionKeyPrefix + erase);
            SessionState.SetString(UploadSessionIndexKey, index);
        }

        /// <summary>Refills the in-memory mirror from SessionState after every domain load.</summary>
        [InitializeOnLoadMethod]
        private static void LoadUploadSessionRecords()
        {
            var ids = SessionState.GetString(UploadSessionIndexKey, "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            lock (_uploadLock)
            {
                _uploadSessionIds.Clear();
                _uploadSessionRecords.Clear();
                foreach (string id in ids)
                {
                    string record = SessionState.GetString(UploadSessionKeyPrefix + id, "");
                    if (record.Length == 0) continue;
                    _uploadSessionIds.Add(id);
                    _uploadSessionRecords[id] = record;
                }
            }
        }

        private static string QuotedOrNone(string s) => string.IsNullOrEmpty(s) ? "(none yet)" : $"\"{OneLine(s)}\"";

        private static string PercentSuffix(float percentage)
            => percentage > 0 ? $" ({Math.Min(1f, percentage) * 100f:F0}%)" : "";

        private static string OneLine(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            string flat = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
            return flat.Length <= 200 ? flat : flat.Substring(0, 197) + "...";
        }

        // ─── internals: auth ───

        private static bool IsLoggedIn(Type apiUserType)
        {
            try
            {
                return GetStaticProp(apiUserType, "IsLoggedIn") is bool b && b;
            }
            catch { return false; }
        }

        private static bool TryLoadSavedCredentials()
        {
            var credType = VRChatTools.FindVrcType(ApiCredentialsTypeName);
            var load = credType?.GetMethod("Load", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
            return load != null && load.Invoke(null, null) is bool b && b;
        }

        internal static string CurrentAccountId()
            => GetProp(GetStaticProp(VRChatTools.FindVrcType(ApiUserTypeName), "CurrentUser"), "id") as string;

        private static string DescribeAuthState(Type apiUserType)
        {
            object user = GetStaticProp(apiUserType, "CurrentUser");
            string name = GetProp(user, "displayName") as string ?? "(unknown)";
            bool canAvatars = GetProp(user, "canPublishAvatars") is bool a && a;
            bool canWorlds = GetProp(user, "canPublishWorlds") is bool w && w;
            return $"Authenticated: logged in to VRChat as '{name}'. canPublishAvatars={canAvatars}, canPublishWorlds={canWorlds}.";
        }

        private static string RequireSdkAndLogin(out Type apiUserType)
        {
            apiUserType = VRChatTools.FindVrcType(ApiUserTypeName);
            if (apiUserType == null)
                return "Error: VRChat SDK not found. Ensure the VRChat SDK is installed.";
            if (!IsLoggedIn(apiUserType))
                return "Error: Not logged in to VRChat. Run CheckVRChatAuthentication first (it can restore a saved session), " +
                       "or ask the user to log in via the SDK Control Panel (OpenVRChatSdkControlPanel).";
            return null;
        }

        internal static string EnsureControlPanelOpen()
        {
            var panelType = VRChatTools.FindVrcType(ControlPanelTypeName);
            if (panelType == null)
                return "Error: VRChat SDK not found. Ensure the VRChat SDK (com.vrchat.avatars or com.vrchat.worlds) is installed.";
            try
            {
                // GetWindow creates the window if needed; the panel registers itself in its
                // constructor, so TryGetBuilder works right afterwards.
                EditorWindow.GetWindow(panelType);
                return null;
            }
            catch (Exception e)
            {
                return $"Error: Failed to open the VRChat SDK Control Panel: {e.Message}";
            }
        }

        // ─── internals: public-release gate ───

        /// <summary>
        /// Uploads may only run where a human can actually click a dialog: in batch mode
        /// both the SDK's copyright-agreement dialog and our public-release dialog would
        /// auto-confirm (EditorUtility.DisplayDialog returns true headlessly).
        /// </summary>
        private static string RequireInteractiveSession()
        {
            return Application.isBatchMode
                ? "Error: Uploading is disabled in batch mode — the VRChat copyright-agreement dialog cannot be shown, " +
                  "so human consent cannot be guaranteed. Run this from an interactive Unity Editor session."
                : null;
        }

        /// <summary>
        /// Hard gate for making content public. The dialog is intentionally a native modal:
        /// only the human at the machine can approve, no tool argument can bypass it.
        /// </summary>
        private static string GatePublicRelease(string kind, string label, bool confirmPublic)
        {
            if (!confirmPublic)
                return "Error: visibility='public' requires confirmPublic=true. " +
                       "Ask the human user for explicit approval first (e.g. via the AskUser tool), then retry with confirmPublic=true.";
            // In batch mode DisplayDialog silently returns true, which would collapse the
            // double gate into the LLM-controlled flag alone — refuse instead.
            if (Application.isBatchMode)
                return "Error: public release requires an interactive Editor session (the confirmation dialog cannot be shown in batch mode).";
            bool approved = EditorUtility.DisplayDialog(
                "VRChat public 公開の確認",
                $"AI エージェントが {kind} '{SanitizeDialogLabel(label)}' を PUBLIC (全ユーザーに公開) に設定しようとしています。\n\n公開してもよろしいですか?",
                "公開する",
                "キャンセル");
            if (!approved)
                return "Cancelled by user: public release was declined in the confirmation dialog. The content stays private.";
            return null;
        }

        /// <summary>Strips control characters (newline injection) from LLM-controlled text before it is embedded in the consent dialog.</summary>
        private static string SanitizeDialogLabel(string label)
        {
            if (string.IsNullOrWhiteSpace(label)) return "(unnamed)";
            var sb = new StringBuilder(label.Length);
            foreach (var c in label)
                sb.Append(char.IsControl(c) ? ' ' : c);
            string clean = sb.ToString().Trim();
            return clean.Length > 64 ? clean.Substring(0, 64) + "…" : clean;
        }

        // ─── internals: SDK builder / task plumbing ───

        internal static object GetSdkBuilder(Type builderInterface, out string error)
        {
            error = null;
            var panelType = VRChatTools.FindVrcType(ControlPanelTypeName);
            var tryGet = panelType?.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .FirstOrDefault(m => m.Name == "TryGetBuilder" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1);
            if (tryGet == null)
            {
                error = "Error: VRCSdkControlPanel.TryGetBuilder not found (VRChat SDK version mismatch?).";
                return null;
            }
            var args = new object[] { null };
            bool ok = tryGet.MakeGenericMethod(builderInterface).Invoke(null, args) is bool b && b;
            if (!ok || args[0] == null)
            {
                error = $"Error: The SDK Control Panel did not provide a builder for {builderInterface.Name}. " +
                        "Make sure the panel is open and the matching SDK (avatars/worlds) is installed, then retry.";
                return null;
            }
            return args[0];
        }

        private sealed class TaskResult
        {
            public object Value;
            public string Error;
            public bool TimedOut;
        }

        /// <summary>
        /// Follows the SDK's build and upload progress events. The events fire on the main thread,
        /// also while the build holds it, and the fields are volatile so an upload job can be
        /// described from the MCP listener side (#33).
        /// </summary>
        private sealed class UploadProgressTracker
        {
            public volatile string Status = "";
            public volatile float Percentage;
            /// <summary>The SDK's latest build progress message (OnSdkBuildProgress).</summary>
            public volatile string BuildStatus = "";
            /// <summary>Whichever of the two messages arrived last, or null before any.</summary>
            public volatile string LastMessage;
            private object _builder;
            private readonly List<KeyValuePair<EventInfo, Delegate>> _handlers = new List<KeyValuePair<EventInfo, Delegate>>();

            public void Attach(object builder)
            {
                _builder = builder;
                // OnSdkUploadProgress is EventHandler<(string, float)>, OnSdkBuildProgress EventHandler<string>.
                // A signature change in a future SDK costs the progress detail, never the upload.
                TryAttach(builder, "OnSdkUploadProgress",
                    new EventHandler<(string, float)>((_, e) => { Status = e.Item1; Percentage = e.Item2; LastMessage = e.Item1; }));
                TryAttach(builder, "OnSdkBuildProgress",
                    new EventHandler<string>((_, status) => { BuildStatus = status; LastMessage = status; }));
            }

            private void TryAttach(object builder, string eventName, Delegate handler)
            {
                try
                {
                    var ev = builder.GetType().GetEvent(eventName);
                    if (ev == null || ev.EventHandlerType != handler.GetType()) return;
                    ev.AddEventHandler(builder, handler);
                    _handlers.Add(new KeyValuePair<EventInfo, Delegate>(ev, handler));
                }
                catch { }
            }

            public void Detach()
            {
                foreach (var h in _handlers)
                {
                    try
                    {
                        if (_builder != null) h.Key.RemoveEventHandler(_builder, h.Value);
                    }
                    catch { }
                }
                _handlers.Clear();
                _builder = null;
            }
        }

        /// <summary>
        /// Polls a VRCApi Task until completion (the SDK's async continuations run on the
        /// Unity main thread, which keeps pumping while this coroutine yields).
        /// </summary>
        private static IEnumerator AwaitTask(Task task, int timeoutSeconds, TaskResult result)
        {
            double deadline = EditorApplication.timeSinceStartup + timeoutSeconds;
            while (!task.IsCompleted)
            {
                if (EditorApplication.timeSinceStartup > deadline)
                {
                    result.TimedOut = true;
                    result.Error = $"Error: VRChat API call timed out after {timeoutSeconds}s (the request may still complete on VRChat's side).";
                    yield break;
                }
                yield return null;
            }
            FinishTask(task, result);
        }

        private static void FinishTask(Task task, TaskResult result)
        {
            if (task.IsFaulted)
            {
                result.Error = "Error: " + Describe(task.Exception);
                return;
            }
            if (task.IsCanceled)
            {
                result.Error = "Error: VRChat API call was cancelled.";
                return;
            }
            try
            {
                result.Value = task.GetType().GetProperty("Result")?.GetValue(task);
            }
            catch (Exception e)
            {
                result.Error = "Error: " + Describe(e);
            }
        }

        /// <summary>Invoke a public static VRCApi method (matched by name + arity) and await its Task.</summary>
        private static IEnumerator InvokeApiTask(string methodName, object[] args, TaskResult result)
            => InvokeApiTask(methodName, args, result, ApiCallTimeoutSeconds);

        /// <summary>As above, with its own wait limit (the upload start calls and CallBudget keep it short, #33).</summary>
        private static IEnumerator InvokeApiTask(string methodName, object[] args, TaskResult result, int timeoutSeconds)
        {
            Task task = null;
            try
            {
                var apiType = VRChatTools.FindVrcType(VrcApiTypeName);
                var method = apiType?.GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .FirstOrDefault(m => m.Name == methodName && m.GetParameters().Length == args.Length);
                if (method == null)
                    result.Error = $"Error: VRCApi.{methodName} not found (VRChat SDK version mismatch?).";
                else
                    task = (Task)method.Invoke(null, args);
            }
            catch (Exception e)
            {
                result.Error = $"Error: VRCApi.{methodName} failed: {Describe(e)}";
            }
            if (result.Error != null || task == null) yield break;

            var wait = AwaitTask(task, timeoutSeconds, result);
            while (wait.MoveNext()) yield return wait.Current;
        }

        /// <summary>GET /avatars or /worlds with user=me + releaseStatus=all (Content Manager query).</summary>
        private static IEnumerator FetchContentList(string endpoint, string itemTypeName, int count, int offset, TaskResult result, int timeoutSeconds)
        {
            Task task = null;
            try
            {
                var apiType = VRChatTools.FindVrcType(VrcApiTypeName);
                var itemType = VRChatTools.FindVrcType(itemTypeName);
                if (apiType == null || itemType == null)
                {
                    result.Error = "Error: VRChat SDK API types not found.";
                }
                else
                {
                    var getMethod = apiType.GetMethods(BindingFlags.Public | BindingFlags.Static)
                        .FirstOrDefault(m => m.Name == "Get" && m.IsGenericMethodDefinition && m.GetParameters().Length == 5);
                    if (getMethod == null)
                    {
                        result.Error = "Error: VRCApi.Get<T> not found (VRChat SDK version mismatch?).";
                    }
                    else
                    {
                        var listType = typeof(List<>).MakeGenericType(itemType);
                        var query = new Dictionary<string, string>
                        {
                            { "user", "me" },
                            { "releaseStatus", "all" },
                            { "n", count.ToString() },
                            { "offset", offset.ToString() },
                        };
                        // (requestUrl, queryParams, forceRefresh, allowRetry, cancellationToken)
                        task = (Task)getMethod.MakeGenericMethod(listType)
                            .Invoke(null, new object[] { endpoint, query, true, false, CancellationToken.None });
                    }
                }
            }
            catch (Exception e)
            {
                result.Error = $"Error: Failed to query VRChat API '{endpoint}': {Describe(e)}";
            }
            if (result.Error != null || task == null) yield break;

            var wait = AwaitTask(task, timeoutSeconds, result);
            while (wait.MoveNext()) yield return wait.Current;
        }

        /// <summary>
        /// Submits a world to Community Labs. <paramref name="budget"/> is the calling tool's client
        /// budget (null in an upload job, which no client waits on).
        /// </summary>
        private static IEnumerator PublishWorldAfterUpload(string worldId, TaskResult outcome, CallBudget budget)
        {
            if (budget != null && budget.Exhausted)
            {
                outcome.Error = "Warning: this call ran out of time before submitting the world to Community Labs (MCP clients give up at about 60 s), " +
                                "so the world stays private. Call UpdateVRChatContentInfo again with only visibility='public' to submit it.";
                yield break;
            }
            var can = new TaskResult();
            var canDrive = InvokeApiTask("GetCanPublishWorld", new object[] { worldId, CancellationToken.None }, can,
                budget?.NextCallSeconds ?? ApiCallTimeoutSeconds);
            while (canDrive.MoveNext()) yield return canDrive.Current;
            if (can.Error != null)
            {
                outcome.Error = $"Warning: could not check Community Labs eligibility: {can.Error} The world stays private.";
                yield break;
            }
            if (!(can.Value is bool canPublish && canPublish))
            {
                outcome.Value = "Note: VRChat refused publishing right now (weekly Community Labs limit or eligibility) — the world stays private.";
                yield break;
            }

            if (budget != null && budget.Exhausted)
            {
                outcome.Error = "Warning: this call ran out of time before submitting the world to Community Labs (MCP clients give up at about 60 s), " +
                                "so the world stays private. Call UpdateVRChatContentInfo again with only visibility='public' to submit it.";
                yield break;
            }
            var publish = new TaskResult();
            var publishDrive = InvokeApiTask("PublishWorld", new object[] { worldId, CancellationToken.None }, publish,
                budget?.NextCallSeconds ?? ApiCallTimeoutSeconds);
            while (publishDrive.MoveNext()) yield return publishDrive.Current;
            if (publish.TimedOut)
                outcome.Error = $"Warning: publish to Community Labs did not answer in time: {publish.Error} " +
                                "Check GetVRChatContentInfo before submitting again.";
            else if (publish.Error != null)
                outcome.Error = $"Warning: publish to Community Labs failed: {publish.Error} The world stays private.";
            else
                outcome.Value = "The world was submitted to Community Labs (public).";
        }

        /// <summary>Takes a world out of Community Labs / public. Error is the bare reason; callers word the warning.</summary>
        private static IEnumerator UnpublishWorld(string worldId, TaskResult outcome, CallBudget budget)
        {
            if (budget != null && budget.Exhausted)
            {
                outcome.Error = "this call ran out of time before unpublishing (MCP clients give up at about 60 s). " +
                                "Call UpdateVRChatContentInfo again with only visibility='private' to unpublish.";
                yield break;
            }
            var unpublish = new TaskResult();
            var drive = InvokeApiTask("UnpublishWorld", new object[] { worldId, CancellationToken.None }, unpublish,
                budget?.NextCallSeconds ?? ApiCallTimeoutSeconds);
            while (drive.MoveNext()) yield return drive.Current;
            if (unpublish.TimedOut)
                outcome.Error = unpublish.Error + " Check GetVRChatContentInfo before unpublishing again.";
            else
                outcome.Error = unpublish.Error;
        }

        /// <summary>
        /// The time one tool call has left for VRChat API calls (#33). MCP clients give up on a call
        /// at about 60 s, so a tool that chains several API calls hands each one only what is left of
        /// <see cref="EditorStateTools.MaxClientWaitSeconds"/>, counted from the tool's start (a
        /// consent dialog the human answers in between counts too), and never more than
        /// <see cref="ApiCallTimeoutSeconds"/>.
        /// </summary>
        private sealed class CallBudget
        {
            private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();

            public int NextCallSeconds
                => Math.Max(0, Math.Min(ApiCallTimeoutSeconds, (int)(EditorStateTools.MaxClientWaitSeconds - _clock.Elapsed.TotalSeconds)));

            /// <summary>Too little left to start another call that could still answer in time.</summary>
            public bool Exhausted => NextCallSeconds < MinApiCallSeconds;
        }

        // ─── internals: reflection & formatting helpers ───

        private static object GetStaticProp(Type type, string name)
        {
            try { return type?.GetProperty(name, BindingFlags.Public | BindingFlags.Static)?.GetValue(null); }
            catch { return null; }
        }

        private static object GetProp(object obj, string name)
        {
            if (obj == null) return null;
            try
            {
                var prop = obj.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                return prop?.GetValue(obj);
            }
            catch { return null; }
        }

        // PropertyInfo.SetValue on a boxed struct mutates the box itself, so the same
        // boxed VRCAvatar/VRCWorld instance can be handed straight to Invoke afterwards.
        private static void SetProp(object obj, string name, object value)
        {
            if (obj == null) return;
            var prop = obj.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (prop != null && prop.CanWrite)
                prop.SetValue(obj, value);
        }

        private static string SafePropToString(PropertyInfo prop, object target)
        {
            try { return prop?.GetValue(target)?.ToString(); }
            catch { return null; }
        }

        internal static string Describe(Exception ex)
        {
            while (true)
            {
                if (ex is AggregateException agg && agg.InnerException != null) { ex = agg.InnerException; continue; }
                if (ex is TargetInvocationException tie && tie.InnerException != null) { ex = tie.InnerException; continue; }
                break;
            }
            if (ex == null) return "Unknown error";
            string apiMessage = null;
            try { apiMessage = ex.GetType().GetProperty("ErrorMessage")?.GetValue(ex) as string; }
            catch { }
            return $"{ex.GetType().Name}: {(string.IsNullOrEmpty(apiMessage) ? ex.Message : apiMessage)}";
        }

        private static List<string> ParseTags(string tags)
        {
            var list = new List<string>();
            if (string.IsNullOrWhiteSpace(tags)) return list;
            foreach (var raw in tags.Split(','))
            {
                var tag = raw.Trim();
                if (tag.Length == 0) continue;
                // The SDK stores user tags with the author_tag_ prefix; content warnings
                // (content_*) may be passed through in full form.
                if (!tag.StartsWith("author_tag_") && !tag.StartsWith("content_") && !tag.StartsWith("system_"))
                    tag = "author_tag_" + tag;
                if (!list.Contains(tag)) list.Add(tag);
            }
            return list;
        }

        private static string ResolveProjectFile(string path)
        {
            try
            {
                path = path.Trim().Replace('\\', '/');
                string full = Path.IsPathRooted(path)
                    ? path
                    : Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), path));
                return File.Exists(full) ? full : null;
            }
            catch { return null; }
        }

        private static string FormatDate(object value)
        {
            return value is DateTime dt && dt > DateTime.MinValue.AddDays(1)
                ? dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
                : "?";
        }

        private static string DescribePlatforms(object unityPackages)
        {
            var packages = unityPackages as IEnumerable;
            if (packages == null) return "?";
            var names = new List<string>();
            foreach (var p in packages)
            {
                var platform = GetProp(p, "Platform") as string;
                if (!string.IsNullOrEmpty(platform) && !names.Contains(platform)) names.Add(platform);
            }
            return names.Count == 0 ? "?" : string.Join(", ", names);
        }

        private static void AppendAvatarList(StringBuilder sb, IEnumerable items, int offset)
        {
            var list = items?.Cast<object>().ToList() ?? new List<object>();
            sb.AppendLine($"Uploaded avatars ({list.Count} fetched, offset {offset}):");
            foreach (var item in list)
            {
                sb.AppendLine($"- {GetProp(item, "ID")} | {GetProp(item, "Name")} | {GetProp(item, "ReleaseStatus")}" +
                              $" | v{GetProp(item, "Version")} | updated {FormatDate(GetProp(item, "UpdatedAt"))}" +
                              $" | platforms: {DescribePlatforms(GetProp(item, "UnityPackages"))}");
            }
            if (list.Count == 0) sb.AppendLine("  (none)");
            sb.AppendLine();
        }

        private static void AppendWorldList(StringBuilder sb, IEnumerable items, int offset)
        {
            var list = items?.Cast<object>().ToList() ?? new List<object>();
            sb.AppendLine($"Uploaded worlds ({list.Count} fetched, offset {offset}):");
            foreach (var item in list)
            {
                sb.AppendLine($"- {GetProp(item, "ID")} | {GetProp(item, "Name")} | {GetProp(item, "ReleaseStatus")}" +
                              $" | v{GetProp(item, "Version")} | capacity {GetProp(item, "Capacity")}" +
                              $" | visits {GetProp(item, "Visits")} | favorites {GetProp(item, "Favorites")}" +
                              $" | updated {FormatDate(GetProp(item, "UpdatedAt"))}");
            }
            if (list.Count == 0) sb.AppendLine("  (none)");
            sb.AppendLine();
        }

        private static string DescribeAvatarDetail(object avatar)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Avatar {GetProp(avatar, "ID")}:");
            sb.AppendLine($"  Name: {GetProp(avatar, "Name")}");
            sb.AppendLine($"  Visibility: {GetProp(avatar, "ReleaseStatus")}");
            sb.AppendLine($"  Description: {GetProp(avatar, "Description")}");
            var tags = GetProp(avatar, "Tags") as IEnumerable;
            sb.AppendLine($"  Tags: {(tags == null ? "(none)" : string.Join(", ", tags.Cast<object>()))}");
            sb.AppendLine($"  Version: {GetProp(avatar, "Version")}");
            sb.AppendLine($"  Author: {GetProp(avatar, "AuthorName")} ({GetProp(avatar, "AuthorId")})");
            sb.AppendLine($"  Created: {FormatDate(GetProp(avatar, "CreatedAt"))}  Updated: {FormatDate(GetProp(avatar, "UpdatedAt"))}");
            sb.AppendLine($"  Platforms: {DescribePlatforms(GetProp(avatar, "UnityPackages"))}");
            sb.AppendLine($"  Image: {GetProp(avatar, "ImageUrl")}");
            return sb.ToString().TrimEnd();
        }

        private static string DescribeWorldDetail(object world)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"World {GetProp(world, "ID")}:");
            sb.AppendLine($"  Name: {GetProp(world, "Name")}");
            sb.AppendLine($"  Visibility: {GetProp(world, "ReleaseStatus")}");
            sb.AppendLine($"  Description: {GetProp(world, "Description")}");
            var tags = GetProp(world, "Tags") as IEnumerable;
            sb.AppendLine($"  Tags: {(tags == null ? "(none)" : string.Join(", ", tags.Cast<object>()))}");
            sb.AppendLine($"  Version: {GetProp(world, "Version")}");
            sb.AppendLine($"  Capacity: {GetProp(world, "Capacity")} (recommended {GetProp(world, "RecommendedCapacity")})");
            sb.AppendLine($"  Visits: {GetProp(world, "Visits")}  Favorites: {GetProp(world, "Favorites")}  Heat: {GetProp(world, "Heat")}");
            sb.AppendLine($"  Author: {GetProp(world, "AuthorName")} ({GetProp(world, "AuthorId")})");
            sb.AppendLine($"  Created: {FormatDate(GetProp(world, "CreatedAt"))}  Updated: {FormatDate(GetProp(world, "UpdatedAt"))}");
            sb.AppendLine($"  Publication: {FormatDate(GetProp(world, "PublicationDate"))}  Labs: {FormatDate(GetProp(world, "LabsPublicationDate"))}");
            sb.AppendLine($"  Platforms: {DescribePlatforms(GetProp(world, "UnityPackages"))}");
            sb.AppendLine($"  Image: {GetProp(world, "ImageUrl")}");
            return sb.ToString().TrimEnd();
        }
    }
}
