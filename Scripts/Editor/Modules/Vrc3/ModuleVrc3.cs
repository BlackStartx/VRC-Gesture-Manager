#if VRC_SDK_VRCSDK3
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BlackStartX.GestureManager.Data;
using BlackStartX.GestureManager.Editor.Data;
using BlackStartX.GestureManager.Editor.Library;
using BlackStartX.GestureManager.Editor.Modules.Vrc3.AvatarDynamics;
using BlackStartX.GestureManager.Editor.Modules.Vrc3.Cache;
using BlackStartX.GestureManager.Editor.Modules.Vrc3.DummyModes;
using BlackStartX.GestureManager.Editor.Modules.Vrc3.OpenSoundControl;
using BlackStartX.GestureManager.Editor.Modules.Vrc3.OpenSoundControl.VisualElements;
using BlackStartX.GestureManager.Editor.Modules.Vrc3.Params;
using BlackStartX.GestureManager.Editor.Modules.Vrc3.RadialSlices;
using BlackStartX.GestureManager.Editor.Modules.Vrc3.Tools;
using BlackStartX.GestureManager.Editor.Modules.Vrc3.Vrc3Debug.Avatar;
using BlackStartX.GestureManager.Editor.Modules.Vrc3.Vrc3Debug.Osc;
using BlackStartX.GestureManager.Library;
using BlackStartX.GestureManager.Modules;
using JetBrains.Annotations;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
using UnityEngine.SceneManagement;
using UnityEngine.UIElements;
using VRC.Core;
using VRC.Dynamics;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Avatars.ScriptableObjects;
using VRC.SDKBase;
using Pose = BlackStartX.GestureManager.Modules.Pose;

namespace BlackStartX.GestureManager.Editor.Modules.Vrc3
{
    public class ModuleVrc3 : ModuleBase
    {
        private static bool CameraRule(Camera camera) => camera.isActiveAndEnabled && camera.targetDisplay == 0;
        internal static Camera MainCamera => Camera.allCameras.FirstOrDefault(CameraRule);
        private Camera Camera => !_camera ? _camera = MainCamera : _camera;

        [PublicAPI] public new readonly VRCAvatarDescriptor AvatarDescriptor;

        private const HideFlags MemoryFlags = HideFlags.HideAndDontSave | HideFlags.HideInInspector;
        private const string OutputName = "Gesture Manager";
        private const int OutputValue = 0;

        internal readonly AvatarTools AvatarTools;
        internal readonly OscModule OscModule;

        internal RadialSliceControl.RadialSettings HeightSettings;
        private Vrc3AvatarDebugWindow _debugAvatarWindow;
        internal Vrc3OscDebugWindow DebugOscWindow;

        private Vector3 _cloneOffset = new(-1, 0, 0);
        private float _cloneSyncDelay = 0.1f;
        private float _lastCloneSync;
        private float _cloneDelay;

        private PlayableGraph _playableGraph;
        private string _paramFilter;
        private Vector3 _baseScale;
        private Vector3 _baseView;
        private float _baseHeight;
        private Camera _camera;
        private float _scale;
        private bool _hooked;

        private readonly Dictionary<ScriptableObject, Vrc3WeightController> _weightControllers = new();
        private readonly Dictionary<ScriptableObject, VisualEpContainer> _oscContainers = new();
        private readonly Dictionary<ScriptableObject, RadialMenu> _radialMenus = new();

        private readonly List<VRCAvatarDescriptor.AnimLayerType> _brokenLayers = new();
        private readonly List<Vrc3Warning> _warnings = new();
        private readonly List<ModuleVrc3> _clones = new();
        private readonly ModuleVrc3 _source;

        [PublicAPI] public readonly Dictionary<string, Vrc3Param> Params = new();
        internal Dictionary<string, Vrc3Param> UserFilteredParams = new();
        internal Dictionary<string, Vrc3Param> VrcFilteredParams = new();
        private readonly List<Vrc3Param> _syncParams = new();

        internal readonly Dictionary<string, VRC_AnimatorTrackingControl.TrackingType> TrackingControls = ModuleVrc3Styles.Data.DefaultTrackingState;
        internal bool LocomotionDisabled;
        internal bool PoseSpace;

        private readonly Dictionary<(Motion, VRCAvatarDescriptor.AnimLayerType), MotionItem> _motions = new();
        internal readonly Dictionary<int, VRCAvatarDescriptor.DebugHash> AnimationHashSet = new();
        private readonly Dictionary<VRCAvatarDescriptor.AnimLayerType, LayerData> _layers = new();
        private readonly Dictionary<Transform, VRCHeadChop.HeadChopData> _scaleFactors = new();
        private readonly Dictionary<ContactBase, DynamicsUsageFlags> _default = new();
        internal readonly HashSet<ContactReceiver> Receivers = new();
        private readonly HashSet<VRCPhysBoneBase> _physBones = new();
        private readonly HashSet<ContactSender> _senders = new();
        private readonly HashSet<VRCHeadChop> _headChops = new();
        private readonly HashSet<Animator> _animators = new();
        private readonly HashSet<Renderer> _renderers = new();
        private readonly HashSet<Cloth> _cloths = new();

        internal readonly Vrc3Param HeadChop;
        internal readonly Vrc3Param PoseIK;
        internal readonly Vrc3Param PoseT;

        private const float CullingDiamondReferenceEyeHeight = 1.70f;
        private const float CullingDiamondYOffset = 0.05f;
        private VRCAvatarDescriptor _memoryClone;
        private GameObject _cullingDiamond;
        private int _preCullCountdown;
        private bool _isCulled;

        internal Vrc3DummyMode DummyMode;
        internal int DebugToolBar;
        internal bool PoseMode;
        internal bool Broken;
        internal bool Edit;

        private static readonly GUILayoutOption SizeOptions = GUILayout.Height(RadialMenu.Size);
        private static readonly GUILayoutOption[] Options = { GUILayout.ExpandWidth(true), SizeOptions };

        internal IEnumerable<RadialMenu> Radials => _radialMenus.Values;
        private VRCExpressionsMenu Menu => AvatarDescriptor.expressionsMenu;
        private VRCExpressionParameters Parameters => AvatarDescriptor.expressionParameters;
        internal PipelineManager Pipeline => AvatarDescriptor.GetComponent<PipelineManager>();
        internal float ViseAmount => AvatarDescriptor.lipSync == VRC_AvatarDescriptor.LipSyncStyle.VisemeBlendShape ? 14 : 100;
        protected override List<HumanBodyBones> PoseBones => Enum.GetValues(typeof(HumanBodyBones)).Cast<HumanBodyBones>().Where(bones => bones != HumanBodyBones.LastBone).ToList();

        public ModuleVrc3(VRCAvatarDescriptor avatarDescriptor, ModuleVrc3 source = null) : base(avatarDescriptor)
        {
            AvatarDescriptor = (_source = source) == null ? avatarDescriptor : LinkToSource(avatarDescriptor);
            AvatarTools = new AvatarTools();
            OscModule = new OscModule(this);

            HeadChop = new Vrc3Param(null, AnimatorControllerParameterType.Bool, OnHeadChopChange);
            PoseIK = new Vrc3Param(null, AnimatorControllerParameterType.Bool, OnIKPoseChange);
            PoseT = new Vrc3Param(null, AnimatorControllerParameterType.Bool, OnTPoseChange);
        }

        public override void Update()
        {
            if (!EditorApplication.isPlaying || EditorApplication.isPlayingOrWillChangePlaymode)
            {
                CloneUpdate();
                if (Broken) return;
                OscModule.Update();
                AvatarTools.OnUpdate(this);
                if (PoseMode) SavePose(AvatarAnimator);
                if (DummyMode != null) DummyMode.Update(Avatar);
                else if (_layers.Any(IsBroken)) OnBrokenSimulation();
                foreach (var pair in _layers) pair.Value.Weight.Update();
                if (_preCullCountdown > 0 && --_preCullCountdown == 0 && !_isCulled) SetAvatarCulled(true);
                if (Settings.simulateCulling) CheckCameraCulling(GetParam(Vrc3DefaultParams.IsAnimatorEnabled));
            }
            else DestroyGraphs();
        }

        private void CheckCameraCulling(Vrc3Param param)
        {
            var camera = Camera;
            if (!camera || param == null) return;
            var isEnabled = Vector3.Distance(Avatar.transform.position, camera.transform.position) < Settings.cullingDistance;
            if (param.BoolValue() != isEnabled) param.Set(this, isEnabled);
        }

        public override void LateUpdate()
        {
            if (PoseMode) SetPose(AvatarAnimator);
            if (_scaleFactors.Count != 0) ResetHeadChops();
            if (DummyMode == null) Avatar.transform.localScale = _baseScale * _scale;
            if (HeadChop.BoolValue()) ApplyHeadChop(GetParam(Vrc3DefaultParams.VRMode));
            foreach (var module in _clones) module.NetPose(module.AvatarAnimator, _cloneSyncDelay);
            AvatarTools.OnLateUpdate(this);
        }

        public override void OnDrawGizmos() => AvatarTools.OnDrawGizmos();

        public override void InitForAvatar()
        {
            MemoryClone();
            StartVrcHooks();

            AvatarAnimator.applyRootMotion = false;
            AvatarAnimator.runtimeAnimatorController = null;
            AvatarAnimator.updateMode = AnimatorUpdateMode.Normal;
            AvatarAnimator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            DestroyGraphs();

            var layerList = AvatarDescriptor.baseAnimationLayers.ToList();
            layerList.AddRange(AvatarDescriptor.specialAnimationLayers);
            layerList.Sort(ModuleVrc3Styles.Data.LayerSort);
            var intCount = layerList.Count + 1;

            const bool add = true;
            const float weightOn = 1f;
            const float weightOff = 0f;

            _playableGraph = PlayableGraph.Create(GestureManager.Version);
            _playableGraph.SetTimeUpdateMode(DirectorUpdateMode.GameTime);
            var mixer = AnimationLayerMixerPlayable.Create(_playableGraph, intCount);
            AnimationPlayableOutput.Create(_playableGraph, OutputName, AvatarAnimator).SetSourcePlayable(mixer);

            _layers.Clear();
            _cloths.Clear();
            _motions.Clear();
            _senders.Clear();
            _default.Clear();
            _headChops.Clear();
            _renderers.Clear();
            _physBones.Clear();
            _animators.Clear();
            _brokenLayers.Clear();
            _scaleFactors.Clear();

            Receivers.Clear();
            AnimationHashSet.Clear();

            for (var i = 1; i < intCount; i++)
            {
                var layer = layerList[i - 1];

                var isFx = layer.type == VRCAvatarDescriptor.AnimLayerType.FX;
                var isAdd = layer.type == VRCAvatarDescriptor.AnimLayerType.Additive;
                var isPose = layer.type is VRCAvatarDescriptor.AnimLayerType.IKPose or VRCAvatarDescriptor.AnimLayerType.TPose;
                var isAction = layer.type is VRCAvatarDescriptor.AnimLayerType.Sitting or VRCAvatarDescriptor.AnimLayerType.Action;
                var isLim = isPose || isAction;

                if (layer.animatorController)
                    foreach (var clip in layer.animatorController.animationClips)
                        if (!_motions.ContainsKey((clip, layer.type)))
                            _motions[(clip, layer.type)] = new MotionItem(clip, layer.type);

                var controller = layer.isDefault ? RequestBuiltInController(layer.type) : layer.animatorController;
                var mask = layer.isDefault || !layer.mask && isFx ? ModuleVrc3Styles.Data.MaskOf(layer.type) : layer.mask;

                var playable = AnimatorControllerPlayable.Create(_playableGraph, Vrc3ProxyOverride.OverrideController(controller));
                var weight = new AnimatorControllerWeight(mixer, playable, i);
                var isNull = playable.GetInput(0).IsNull();
                _layers[layer.type] = new LayerData { Playable = playable, Weight = weight, Empty = isNull, Parameters = RadialMenuUtility.GetParameters(playable) };

                mixer.ConnectInput(i, playable, OutputValue, weightOn);

                if (isLim) mixer.SetInputWeight(i, weightOff);
                if (isAdd) mixer.SetLayerAdditive((uint)i, add);
                if (mask) mixer.SetLayerMaskFromAvatarMask((uint)i, mask);
            }

            HeightSettings = RadialSliceControl.RadialSettings.Height(_baseHeight = AvatarDescriptor.ViewPosition.y);
            foreach (var hash in AvatarDescriptor.animationHashSet) AnimationHashSet[hash.hash] = hash;
            foreach (var menu in Radials) menu.Set(Menu);
            _baseView = AvatarDescriptor.ViewPosition;
            _baseScale = Avatar.transform.localScale;
            InitParams(Parameters);

            GetParam(Vrc3DefaultParams.Afk).InternalSet(0f);
            GetParam(Vrc3DefaultParams.Seated).InternalSet(0f);
            GetParam(Vrc3DefaultParams.Upright).InternalSet(1f);
            GetParam(Vrc3DefaultParams.Grounded).InternalSet(1f);
            GetParam(Vrc3DefaultParams.InStation).InternalSet(0f);
            GetParam(Vrc3DefaultParams.PreviewMode).InternalSet(0f);
            GetParam(Vrc3DefaultParams.TrackingType).InternalSet(3f);
            GetParam(Vrc3DefaultParams.AvatarVersion).InternalSet(3f);
            GetParam(Vrc3DefaultParams.IsAnimatorEnabled).InternalSet(1f);
            GetParam(Vrc3DefaultParams.ScaleFactorInverse).InternalSet(1f);

            GetParam(Vrc3DefaultParams.ScaleFactor).InternalSet(_scale = 1f);
            GetParam(Vrc3DefaultParams.EyeHeightAsMeters).InternalSet(_baseHeight);
            GetParam(Vrc3DefaultParams.EyeHeightAsPercent).InternalSet((_baseHeight - 0.2f) / 4.8F);

            GetParam(Vrc3DefaultParams.VRMode).InternalSet(Settings.vrMode ? 1f : 0f);
            GetParam(Vrc3DefaultParams.IsLocal).InternalSet(Settings.isRemote ? 0f : 1f);
            GetParam(Vrc3DefaultParams.IsOnFriendsList).InternalSet(Settings.isOnFriendsList ? 1f : 0f);

            _playableGraph.Play();
            _playableGraph.Evaluate(0f);
            if (_brokenLayers.Count != 0) TryAddWarning(new Vrc3Warning("Animator Controllers", "Some default Animator Controllers have changed!", true, "Restore Controllers", RestoreDefaultControllers));

            Left = GetParam(Vrc3DefaultParams.GestureLeft).IntValue();
            Right = GetParam(Vrc3DefaultParams.GestureRight).IntValue();

            GetParam(Vrc3DefaultParams.Vise).SetOnChange(OnViseChange);
            GetParam(Vrc3DefaultParams.VRMode).SetOnChange(OnVrModeChange);
            GetParam(Vrc3DefaultParams.Seated).SetOnChange(OnSeatedChange);
            GetParam(Vrc3DefaultParams.IsLocal).SetOnChange(OnIsLocalChange);
            GetParam(Vrc3DefaultParams.VelocityX).SetOnChange(OnVelocityChange);
            GetParam(Vrc3DefaultParams.VelocityY).SetOnChange(OnVelocityChange);
            GetParam(Vrc3DefaultParams.VelocityZ).SetOnChange(OnVelocityChange);
            GetParam(Vrc3DefaultParams.GestureLeft).SetOnChange(OnGestureLeftChange);
            GetParam(Vrc3DefaultParams.GestureRight).SetOnChange(OnGestureRightChange);
            GetParam(Vrc3DefaultParams.IsOnFriendsList).SetOnChange(OnIsOnFriendsListChange);
            GetParam(Vrc3DefaultParams.IsAnimatorEnabled).SetOnChange(OnAnimatorEnabledChange);
            GetParam(Vrc3DefaultParams.EyeHeightAsMeters).SetOnChange(OnEyeHeightAsMetersChange);

            PoseOf(Settings.initialPose)?.Set(this, true);

            foreach (var physBone in AvatarComponents<VRCPhysBoneBase>()) PhysBoneBaseSetup(physBone);
            foreach (var receiver in AvatarComponents<ContactReceiver>()) ReceiverBaseSetup(receiver);
            foreach (var coSender in AvatarComponents<ContactSender>()) SenderBaseSetup(coSender);
            foreach (var headChop in AvatarComponents<VRCHeadChop>()) HeadChopBaseSetup(headChop);
            foreach (var vRaycast in AvatarComponents<VRCRaycast>()) RaycastBaseSetup(vRaycast);
            foreach (var animator in AvatarComponents<Animator>()) AnimatorBaseSetup(animator);
            foreach (var renderer in AvatarComponents<Renderer>()) RendererBaseSetup(renderer);
            foreach (var cloth in AvatarComponents<Cloth>()) ClothBaseSetup(cloth);
            HeadChopIfNotChopped(HumanBodyBones.Head);
            _animators.Add(AvatarAnimator);

            OscModule.Resume();
        }

        private void MemoryClone()
        {
            if (!_memoryClone) (_memoryClone = UnityEngine.Object.Instantiate(AvatarDescriptor)).gameObject.name = $"{Avatar.name} (Memory Clone)";
            _memoryClone.gameObject.hideFlags = MemoryFlags;
            _memoryClone.gameObject.SetActive(false);
        }

        protected override void Unlink()
        {
            CloseDebugWindows();
            AvatarTools.Unlink(this);
            if (OscModule.Enabled) OscModule.Stop();
            DummyMode?.StopExecution();
            if (AvatarAnimator) ForgetAvatar();
            StopVisualElements();
            StopVrcHooks();
            RemoveClones();
            if (_memoryClone) UnityEngine.Object.DestroyImmediate(_memoryClone.gameObject);
        }

        public override void EditorHeader()
        {
            if (_warnings == null || Broken) return;
            using (new GmgLayoutHelper.GuiBackground(Color.yellow))
                for (var intIdx = _warnings.Count - 1; intIdx >= 0; intIdx--)
                    ShowWarning(_warnings[intIdx]);
        }

        public override void EditorContent(object editor, VisualElement element)
        {
            var customEditor = editor as UnityEditor.Editor;
            if (!customEditor) return;

            var menu = GetOrCreateRadial(customEditor, true);
            var oscContainer = GetOrCreateOscContainer(customEditor);
            var weightController = GetOrCreateWeightController(customEditor);

            using (new GmgLayoutHelper.GuiEnabled(!Broken))
            {
                GmgLayoutHelper.MyToolbar(ref menu.ToolBar, new (string, Action)[]
                {
                    ("Gestures", () => EditorContentGesture(element, weightController)),
                    ("Tools", () => AvatarTools.Gui(this)),
                    ("Debug", () => EditorContentDebug(menu))
                });
            }

            GUILayout.Space(4);
            GmgLayoutHelper.Divisor(1);

            if (!Broken)
                switch (menu.ToolBar.Selected)
                {
                    case 0:
                        ShowRadialMenu(menu, element);
                        break;
                    case 2:
                        ShowDebugMenu(element, oscContainer, menu);
                        break;
                }
            else ShowError(menu);

            menu.CheckCondition(this, menu);
            oscContainer.CheckCondition(this, menu);
            weightController.CheckCondition(this, menu);
            if (IsWatchingDebugParameters(menu) || IsWatchingAnimatorPerformance(menu)) customEditor.Repaint();
        }

        protected override void OnNewLeft(int left) => Params[Vrc3DefaultParams.GestureLeft].Set(this, left);

        protected override void OnNewRight(int right) => Params[Vrc3DefaultParams.GestureRight].Set(this, right);

        public override string GetGestureTextNameByIndex(int gestureIndex) => GestureManagerStyles.Data.GestureNames[gestureIndex];

        protected override Animator OnCustomAnimationPlay(AnimationClip clip)
        {
            if (!clip) return Vrc3TestMode.Disable(DummyMode);
            if (DummyMode is not Vrc3TestMode testMode) testMode = new Vrc3TestMode(this);
            return testMode.Test(clip);
        }

        protected override List<string> CheckErrors()
        {
            var errorList = base.CheckErrors();
            errorList.AddRange(RadialMenuUtility.CheckErrors(AvatarDescriptor.expressionsMenu, AvatarDescriptor.expressionParameters));
            return errorList;
        }

        /* ╭────────────────────────────╮ *
         * │         Editor GUI         │ *
         * ╰────────────────────────────╯ */

        private void EditorContentGesture(VisualElement element, Vrc3WeightController weightController)
        {
            using (new EditorGUILayout.HorizontalScope())
            using (new GmgLayoutHelper.GuiEnabled(DummyMode == null && !Broken))
            {
                using (new GUILayout.VerticalScope())
                {
                    GUILayout.Label("Left Hand", GestureManagerStyles.GuiHandTitle);
                    weightController.RenderLeft(element);
                    using (new GUILayout.VerticalScope()) GestureManagerEditor.OnCheckBoxGuiHand(this, GestureHand.Left, Left, null);
                    var rect = GUILayoutUtility.GetLastRect();
                    var isContained = rect.Contains(Event.current.mousePosition);
                    GestureDrag = (Event.current.type == EventType.MouseDown && isContained) || Event.current.type != EventType.MouseUp && GestureDrag;
                    if (isContained && GestureDrag && Event.current.type == EventType.MouseDrag) OnNewLeft((int)((Event.current.mousePosition.y - rect.y) / rect.height * 7) + 1);
                }

                using (new GUILayout.VerticalScope())
                {
                    GUILayout.Label("Right Hand", GestureManagerStyles.GuiHandTitle);
                    weightController.RenderRight(element);
                    using (new GUILayout.VerticalScope()) GestureManagerEditor.OnCheckBoxGuiHand(this, GestureHand.Right, Right, null);
                    var rect = GUILayoutUtility.GetLastRect();
                    var isContained = rect.Contains(Event.current.mousePosition);
                    GestureDrag = (Event.current.type == EventType.MouseDown && isContained) || Event.current.type != EventType.MouseUp && GestureDrag;
                    if (isContained && GestureDrag && Event.current.type == EventType.MouseDrag) OnNewRight((int)((Event.current.mousePosition.y - rect.y) / rect.height * 7) + 1);
                }
            }
        }

        private void EditorContentDebug(RadialMenu menu)
        {
            GmgLayoutHelper.MyToolbar(ref menu.DebugToolBar, new (string, Action)[]
            {
                ("Avatar", EditorContentDebugAvatar),
                ("Open Sound Control", OscModule.ControlPanel)
            });
        }

        private void EditorContentDebugAvatar()
        {
            GUILayout.Label("Avatar Debug", GestureManagerStyles.GuiHandTitle);
            GUILayout.Label(!_debugAvatarWindow ? Vrc3AvatarDebugWindow.Text.D.Subtitle : Vrc3AvatarDebugWindow.Text.W.Subtitle, GestureManagerStyles.Centered);

            GUILayout.Space(!_debugAvatarWindow ? 10 : 11);
            if (_debugAvatarWindow) GUILayout.Label(Vrc3AvatarDebugWindow.Text.W.Message, GestureManagerStyles.Centered);
            else DebugToolBar = Vrc3AvatarDebugWindow.Static.DebugToolbar(DebugToolBar);
            GUILayout.Space(!_debugAvatarWindow ? 10 : 11);

            GUILayout.Label(!_debugAvatarWindow ? Vrc3AvatarDebugWindow.Text.D.Hint : Vrc3AvatarDebugWindow.Text.W.Hint, GestureManagerStyles.Centered);
            GUILayout.Space(7);
            using (new GUILayout.HorizontalScope())
            using (new GmgLayoutHelper.FlexibleScope())
                if (GmgLayoutHelper.DebugButton(!_debugAvatarWindow ? Vrc3AvatarDebugWindow.Text.D.Button : Vrc3AvatarDebugWindow.Text.W.Button))
                    SwitchDebugAvatarView();

            GUILayout.Space(6);
        }

        /* ╭────────────────────────────╮ *
         * │           Clones           │ *
         * ╰────────────────────────────╯ */

        public void CloneGui()
        {
            GUILayout.Label(_clones.Count == 0 ? "Use the buttons above to create clones!" : "Clones", GestureManagerStyles.GuiHandTitle);
            foreach (var module in _clones)
                using (new GmgLayoutHelper.GuiBackground(module.GetParam(Vrc3DefaultParams.IsOnFriendsList).BoolValue() ? Color.yellow : Color.cyan))
                using (new GUILayout.HorizontalScope(GestureManagerStyles.EmoteError))
                    CloneGui(module);
            CloneSettingsGui();
        }

        private void CloneSettingsGui(float leftValue = 0, float rightValue = 10)
        {
            if (_clones.Count != 0) GUILayout.Label("Settings", GestureManagerStyles.GuiHandTitle);
            if (GmgLayoutHelper.Vector3Field("Clone Distance:", ref _cloneOffset)) ReorderClones();
            _cloneSyncDelay = GmgLayoutHelper.Slider("Network Delay:", _cloneSyncDelay, leftValue, rightValue);
        }

        private void CloneGui(ModuleVrc3 module, string label = null, float leftValue = 0, float rightValue = 10)
        {
            using (new GUILayout.VerticalScope())
            {
                GUILayout.Label(module.Avatar.name);
                using (new GUILayout.HorizontalScope())
                {
                    GUILayout.Label("Delay: ");
                    module._cloneDelay = GmgLayoutHelper.Slider(label, module._cloneDelay, leftValue, rightValue);
                }
            }

            var isOnFriendParam = module.GetParam(Vrc3DefaultParams.IsOnFriendsList);
            if (GmgLayoutHelper.IconButton(ModuleVrc3Styles.IsOnFriendsList))
            {
                isOnFriendParam.Set(module, !isOnFriendParam.BoolValue());
                module.Avatar.name = Clone(isOnFriendParam.BoolValue());
            }

            using (new GmgLayoutHelper.GuiBackground(Color.red))
                if (GmgLayoutHelper.IconButton(ModuleVrc3Styles.Back))
                    UnityEngine.Object.DestroyImmediate(module.AvatarDescriptor);
        }

        private VRCAvatarDescriptor LinkToSource(VRCAvatarDescriptor copy)
        {
            var data = new GameObject { hideFlags = MemoryFlags, name = Avatar.name };
            var aPipeline = copy.GetComponent<PipelineManager>();
            copy = GmgComponentUtility.MoveComponent(copy, data);
            GmgComponentUtility.MoveComponent(aPipeline, data);
            copy.gameObject.hideFlags = MemoryFlags;
            _memoryClone = _source._memoryClone;
            return copy;
        }

        internal void SpawnClone(ModuleSettings settings)
        {
            var cloneDescriptor = UnityEngine.Object.Instantiate(_memoryClone);
            cloneDescriptor.gameObject.name = Clone(settings.isOnFriendsList);
            cloneDescriptor.transform.position = NextClonePosition();
            var module = new ModuleVrc3(cloneDescriptor, this);
            module.Avatar.SetActive(true);
            module.Connect(settings);
            _clones.Add(module);
        }

        private string Clone(bool isOnFriendsList) => $"{Avatar.name} ({(isOnFriendsList ? "Friend" : "Remote")})";

        private Vector3 NextClonePosition() => Avatar.transform.position + _cloneOffset * (_clones.Count + 1);

        private void CloneUpdate()
        {
            var isSync = Time.time - _lastCloneSync > _cloneSyncDelay;
            for (var index = 0; index < _clones.Count; index++)
                if (_clones[index].IsCloneInvalid()) RemoveClone(index--);
                else if (isSync) _clones[index].Sync();
            if (isSync) _lastCloneSync = Time.time;
        }

        private void Sync()
        {
            SavePose(_source.AvatarAnimator);
            AvatarDescriptor.StartCoroutine(SyncCoRoutine(_source._syncParams.Select(param => param.SyncValue()).ToArray(), Time.time));
        }

        private IEnumerator SyncCoRoutine(float[] valueArray, float startTime)
        {
            while (Time.time - startTime < _cloneDelay) yield return null;
            for (var index = 0; index < valueArray.Length; index++) _syncParams[index].Set(this, valueArray[index]);
        }

        private bool IsCloneInvalid() => !Avatar || !AvatarAnimator || !AvatarDescriptor || _layers.Any(IsBroken);

        private void RemoveClones()
        {
            foreach (var cloneModule in _clones) cloneModule.DestroyCloneObjects();
            _clones.Clear();
        }

        private void RemoveClone(int index)
        {
            _clones[index].DestroyCloneObjects();
            _clones.RemoveAt(index);
            ReorderClones();
        }

        private void ReorderClones()
        {
            for (var index = 0; index < _clones.Count; index++) _clones[index].Avatar.transform.position = Avatar.transform.position + _cloneOffset * (index + 1);
        }

        private void DestroyCloneObjects()
        {
            if (AvatarDescriptor) UnityEngine.Object.Destroy(AvatarDescriptor.gameObject);
            if (Avatar) UnityEngine.Object.Destroy(Avatar);
        }

        /* ╭────────────────────────────╮ *
         * │          Function          │ *
         * ╰────────────────────────────╯ */

        private IEnumerable<T> AvatarComponents<T>(bool includeInactive = true) where T : Component => Avatar.GetComponentsInChildren<T>(includeInactive);

        private bool IsWatchingDebugParameters(RadialMenu menu) => menu.ToolBar.Selected == 2 && menu.DebugToolBar.Selected == 0 && DebugToolBar == 0;

        private bool IsWatchingAnimatorPerformance(RadialMenu menu) => menu.ToolBar.Selected == 1 && AvatarTools.PerformanceAnimator.Watching;

        private AnimParameterAccessAvatarGmg ParamAccess(string parameter) => new(this, parameter);

        private void RemoveVise() => SetViseVisual(0);

        private void OnBrokenSimulation()
        {
            Broken = true;
            foreach (var menu in Radials) menu.ToolBar.Selected = 0;
            if (OscModule.Enabled) OscModule.Stop();
            CloseDebugWindows();
        }

        private void CloseDebugWindows()
        {
            if (_debugAvatarWindow) _debugAvatarWindow.Close();
            if (DebugOscWindow) DebugOscWindow.Close();
        }

        private void SetVelocityMag()
        {
            GetParam(Vrc3DefaultParams.VelocityMagnitude).Set(this, new Vector3(
                GetParam(Vrc3DefaultParams.VelocityX).FloatValue(),
                GetParam(Vrc3DefaultParams.VelocityY).FloatValue(),
                GetParam(Vrc3DefaultParams.VelocityZ).FloatValue()
            ).magnitude);
        }

        private AnimatorController RequestBuiltInController(VRCAvatarDescriptor.AnimLayerType type)
        {
            var controller = ModuleVrc3Styles.Data.ControllerOf(type);
            var restoreAsset = ModuleVrc3Styles.Data.RestoreOf(type);

            if (!controller || !CheckIntegrity(new FileInfo(NameOf(controller)), new FileInfo(NameOf(restoreAsset)))) _brokenLayers.Add(type);
            return !controller ? new AnimatorController() : controller;
        }

        private void StopVisualElements()
        {
            foreach (var container in _oscContainers.Values) container.StopRendering();
            foreach (var weight in _weightControllers.Values) weight.StopRendering();
            foreach (var menu in Radials) menu.StopRendering();
        }

        internal void ReloadColors()
        {
            foreach (var weight in _weightControllers.Values) weight.ReloadColors();
            foreach (var menu in Radials) menu.ReloadColors();
        }

        private void SwitchDebugAvatarView() => _debugAvatarWindow = !_debugAvatarWindow ? Vrc3AvatarDebugWindow.Create(this) : Vrc3AvatarDebugWindow.Close(_debugAvatarWindow);

        internal void SwitchDebugOscView() => DebugOscWindow = !DebugOscWindow ? Vrc3OscDebugWindow.Create(this) : Vrc3OscDebugWindow.Close(DebugOscWindow);

        private void ShowDebugMenu(VisualElement root, VisualEpContainer holder, RadialMenu menu)
        {
            switch (menu.DebugToolBar.Selected)
            {
                case 0 when _debugAvatarWindow:
                case 1 when DebugOscWindow:
                    return;
            }

            DebugContext(root, holder, menu.DebugToolBar.Selected, EditorGUIUtility.currentViewWidth - 60, false);
            GUILayout.Space(4);
            GmgLayoutHelper.Divisor(1);
        }

        internal void DebugContext(VisualElement root, VisualEpContainer holder, int selected, float width, bool fullScreen)
        {
            if (DummyMode == null)
            {
                switch (selected)
                {
                    case 0:
                        Vrc3AvatarDebugWindow.Static.DebugLayout(this, width, fullScreen, _layers);
                        break;
                    case 1:
                        OscModule.DebugLayout(root, holder, width);
                        break;
                }
            }
            else Vrc3AvatarDebugWindow.Static.DummyLayout(DummyMode.ModeName);
        }

        private void ShowWarning(Vrc3Warning warning)
        {
            using (new GUILayout.VerticalScope(GestureManagerStyles.EmoteError))
            {
                GUILayout.Label(warning.Title, GestureManagerStyles.TextWarningHeader);
                var rect = GUILayoutUtility.GetLastRect();
                rect.x += rect.width - (rect.width = 30) / 2 - rect.y + (rect.y -= rect.height - (rect.height = 30) / 3) + 7;
                using (new GmgLayoutHelper.GuiContent(GestureManagerStyles.IconContentColor))
                    if (warning.Closable && GUI.Button(rect, GestureManagerStyles.CloseTexture, GUI.skin.label))
                        TryRemoveWarning(warning);

                GUILayout.Space(5);
                using (new GUILayout.HorizontalScope())
                using (new GmgLayoutHelper.FlexibleScope())
                    GUILayout.Label(warning.Description, GestureManagerStyles.TextWarning);

                if (warning.Action == null) return;
                GUILayout.Space(10);
                using (new GUILayout.HorizontalScope())
                using (new GmgLayoutHelper.FlexibleScope())
                    if (GmgLayoutHelper.DebugButton(warning.Button))
                        warning.Action();
            }
        }

        private void ShowRadialMenu(RadialMenu menu, VisualElement element)
        {
            GUILayout.Label("Radial Menu", GestureManagerStyles.GuiHandTitle);
            var rect = GUILayoutUtility.GetLastRect();
            GUILayoutUtility.GetRect(new GUIContent(), GUIStyle.none, Options);
            menu.Render(element, GmgLayoutHelper.GetLastRect(ref menu.Rect));
            menu.ShowRadialFooter();
            rect.y += 10;
            rect.x += rect.width - 16;
            rect.width = rect.height = 16;
            if (GUI.Button(rect, GestureManagerStyles.PlusTexture, GUIStyle.none)) Vrc3FloatingMenu.Create(this);
        }

        private void RestoreDefaultControllers()
        {
            var deleted = false;

            foreach (var brokenLayer in _brokenLayers)
            {
                var pString = AssetDatabase.GetAssetPath(ModuleVrc3Styles.Data.RestoreOf(brokenLayer));
                var newString = AssetDatabase.GetAssetPath(ModuleVrc3Styles.Data.ControllerOf(brokenLayer));
                if (!string.IsNullOrEmpty(pString) && !string.IsNullOrEmpty(newString)) AssetDatabase.CopyAsset(pString, newString);
                else deleted = true;
            }

            const string message = "It seems some controllers have been moved or have been deleted!\n\nPlease reimport the Gesture Manager to fix this.";
            if (deleted) EditorUtility.DisplayDialog("Restore Error!", message, "Ok");

            ReloadScene();
        }

        [PublicAPI]
        public RadialMenu GetOrCreateRadial(ScriptableObject editor) => GetOrCreateRadial(editor, false);

        internal RadialMenu GetOrCreateRadial(ScriptableObject editor, bool official)
        {
            if (_radialMenus.TryGetValue(editor, out var radial)) return radial;

            if (TryGetFirst(_radialMenus, valuePair => !valuePair.Key, out var pair))
            {
                _radialMenus[editor] = pair.Value;
                _radialMenus.Remove(pair.Key);
                return _radialMenus[editor];
            }

            _radialMenus[editor] = new RadialMenu(this, official);
            _radialMenus[editor].Set(Menu);
            return _radialMenus[editor];
        }

        private Vrc3WeightController GetOrCreateWeightController(ScriptableObject editor)
        {
            if (_weightControllers.TryGetValue(editor, out var controller)) return controller;

            if (TryGetFirst(_weightControllers, valuePair => !valuePair.Key, out var pair))
            {
                _weightControllers[editor] = pair.Value;
                _weightControllers.Remove(pair.Key);
                return _weightControllers[editor];
            }

            _weightControllers[editor] = new Vrc3WeightController(this);
            return _weightControllers[editor];
        }

        private VisualEpContainer GetOrCreateOscContainer(ScriptableObject editor)
        {
            if (_oscContainers.TryGetValue(editor, out var container)) return container;

            if (TryGetFirst(_oscContainers, valuePair => !valuePair.Key, out var pair))
            {
                _oscContainers[editor] = pair.Value;
                _oscContainers.Remove(pair.Key);
                return _oscContainers[editor];
            }

            _oscContainers[editor] = new VisualEpContainer();
            return _oscContainers[editor];
        }

        public void UpdateRunning()
        {
            foreach (var menu in Radials) menu.UpdateRunning();
        }

        private void OnScaleChanged()
        {
            Avatar.transform.localScale = _baseScale * _scale;
            AvatarDescriptor.ViewPosition = _baseView * _scale;
            foreach (var cloth in _cloths) ScaleCloth(cloth);
        }

        public void ResetAvatar()
        {
            ResetHeight();
            ResetHeadChops();
            ResetContactsFlags();
            AvatarAnimator.Rebind();
            InitForAvatar();
        }

        public void ResetPoses()
        {
            var manager = PhysBoneManager.Inst;
            foreach (var pose in _physBones.Select(bone => manager.FindPose(bone.chainId)).Where(pose => pose != null))
                manager.RemovePose(pose);
        }

        private void ResetContactsFlags(bool isRemote = false)
        {
            foreach (var sender in _senders) sender.contentTypes = ContactFlagsFor(isRemote, sender);
            foreach (var receiver in Receivers) receiver.contentTypes = ContactFlagsFor(isRemote, receiver);
        }

        public void ResetHeight() => GetParam(Vrc3DefaultParams.EyeHeightAsMeters).Set(this, _baseHeight);

        internal void ForgetAvatar()
        {
            RemoveVise();
            ResetHeight();
            RemoveClones();
            ResetHeadChops();
            ResetContactsFlags();
            SetAvatarCulled(false);
            if (OscModule.Enabled) OscModule.Forget();
            AvatarAnimator.Rebind();
            _paramFilter = null;
            Params.Clear();
            DestroyGraphs();
        }

        private void DestroyGraphs()
        {
            if (_playableGraph.IsValid()) _playableGraph.Destroy();
            if (AvatarAnimator.playableGraph.IsValid()) AvatarAnimator.playableGraph.Destroy();
        }

        private void SetViseVisual(int vise)
        {
            var skinnedMesh = AvatarDescriptor.VisemeSkinnedMesh;

            switch (AvatarDescriptor.lipSync)
            {
                case VRC_AvatarDescriptor.LipSyncStyle.JawFlapBone:
                    if (!AvatarDescriptor.lipSyncJawBone) return;
                    AvatarDescriptor.lipSyncJawBone.transform.rotation = vise == 0 ? AvatarDescriptor.lipSyncJawClosed : AvatarDescriptor.lipSyncJawOpen;
                    return;
                case VRC_AvatarDescriptor.LipSyncStyle.JawFlapBlendShape:
                    if (!skinnedMesh) return;
                    SetBlendShapeWeight(skinnedMesh, AvatarDescriptor.MouthOpenBlendShapeName, vise);
                    return;
                case VRC_AvatarDescriptor.LipSyncStyle.VisemeBlendShape:
                    if (AvatarDescriptor.VisemeBlendShapes == null || !skinnedMesh) return;
                    for (var i = 0; i < AvatarDescriptor.VisemeBlendShapes.Length; i++) SetBlendShapeWeight(skinnedMesh, AvatarDescriptor.VisemeBlendShapes[i], i == vise ? 100.0f : 0.0f);
                    return;
                case VRC_AvatarDescriptor.LipSyncStyle.Default:
                case VRC_AvatarDescriptor.LipSyncStyle.VisemeParameterOnly:
                default: return;
            }
        }

        private Vrc3Param PoseOf(Pose pose) => pose switch
        {
            Pose.PoseIK => PoseIK,
            Pose.PoseT => PoseT,
            _ => null
        };

        private void HeadChopIfNotChopped(HumanBodyBones bodyBone)
        {
            if (!AvatarAnimator.isHuman) return;
            var boneTransform = AvatarAnimator.GetBoneTransform(bodyBone);
            if (!boneTransform || _headChops.Any(chop => chop.targetBones.Any(bone => bone.transform == boneTransform))) return;
            var headChop = boneTransform.gameObject.AddComponent<VRCHeadChop>();
            headChop.targetBones = new[] { new VRCHeadChop.HeadChopBone { transform = boneTransform, scaleFactor = 0.0001f } };
            headChop.hideFlags = HideFlags.HideAndDontSave;
            _headChops.Add(headChop);
        }

        private void ApplyHeadChop(Vrc3Param vrParam)
        {
            _scaleFactors.Clear();
            foreach (var chop in _headChops.Where(chopComp => (bool)chopComp)) chop.AppendDesiredTransformScaleFactors(_scaleFactors, vrParam.BoolValue(), Avatar.transform);
            if (_scaleFactors.Count != 0) EvaluateHierarchyRecursive(Avatar.transform);
        }

        private void EvaluateHierarchyRecursive(Transform currentTransform, float accumulatedParentFactor = 1.0f)
        {
            if (_scaleFactors.TryGetValue(currentTransform, out var data))
            {
                currentTransform.localScale = data.OriginalLocalScale * (Mathf.Max(data.DesiredAppliedScaleFactor, 1e-6f) / Mathf.Max(accumulatedParentFactor, 1e-6f));
                currentTransform.position = Avatar.transform.TransformPoint(data.OriginalRootSpacePosition);
                accumulatedParentFactor = Mathf.Max(data.DesiredAppliedScaleFactor, 1e-6f);
            }

            for (var i = 0; i < currentTransform.childCount; i++) EvaluateHierarchyRecursive(currentTransform.GetChild(i), accumulatedParentFactor);
        }

        private void ResetHeadChops()
        {
            if (_scaleFactors.Count == 0) return;

            foreach (var (dTransform, data) in _scaleFactors)
            {
                if (!dTransform) continue;
                dTransform.localPosition = data.OriginalLocalPosition;
                dTransform.localScale = data.OriginalLocalScale;
            }

            _scaleFactors.Clear();
        }

        internal void EnableEditMode() => DummyMode = new Vrc3EditMode(this, _motions.Values);

        private void OnEditorPauseChange(PauseState obj) => OnEditorPauseChange(obj == PauseState.Paused, Vrc3Warning.PausedEditor);

        private void OnTPoseChange(Vrc3Param param, float state) => _layers[VRCAvatarDescriptor.AnimLayerType.TPose].Weight.Set(state);

        private void OnIKPoseChange(Vrc3Param param, float state) => _layers[VRCAvatarDescriptor.AnimLayerType.IKPose].Weight.Set(state);

        private void OnIsOnFriendsListChange(Vrc3Param param, float isFriend) => Settings.isOnFriendsList = isFriend > 0.5f;

        private void OnIsLocalChange(Vrc3Param param, float local) => ResetContactsFlags(Settings.isRemote = local < 0.5f);

        private void OnVrModeChange(Vrc3Param param, float vrMode) => Settings.vrMode = vrMode > 0.5f;

        private void OnVelocityChange(Vrc3Param param, float velocity) => SetVelocityMag();

        private void OnHeadChopChange(Vrc3Param param, float chops) => ResetHeadChops();

        private void OnGestureLeftChange(Vrc3Param param, float left)
        {
            if (Left == 0) GetParam(Vrc3DefaultParams.GestureLeftWeight).Set(this, 1f);
            if (left == 0) GetParam(Vrc3DefaultParams.GestureLeftWeight).Set(this, 0f);
            Left = (int)left;
        }

        private void OnGestureRightChange(Vrc3Param param, float right)
        {
            if (Right == 0) GetParam(Vrc3DefaultParams.GestureRightWeight).Set(this, 1f);
            if (right == 0) GetParam(Vrc3DefaultParams.GestureRightWeight).Set(this, 0f);
            Right = (int)right;
        }

        private void OnAnimatorEnabledChange(Vrc3Param param, float enabledValue)
        {
            var isAnimatorEnabled = enabledValue >= 0.5f;
            _preCullCountdown = isAnimatorEnabled ? 0 : 1;
            if (isAnimatorEnabled && _isCulled) SetAvatarCulled(false);
        }

        private void OnEyeHeightAsMetersChange(Vrc3Param param, float height)
        {
            _scale = height / _baseHeight;
            GetParam(Vrc3DefaultParams.ScaleModified).Set(this, !RadialMenuUtility.Is(param.FloatValue(), _baseHeight));
            GetParam(Vrc3DefaultParams.ScaleFactor).Set(this, _scale);
            GetParam(Vrc3DefaultParams.ScaleFactorInverse).Set(this, 1f / _scale);
            GetParam(Vrc3DefaultParams.EyeHeightAsPercent).Set(this, (height - 0.2f) / 4.8F);
            OnScaleChanged();
        }

        private void OnViseChange(Vrc3Param param, float fVise)
        {
            var vise = (int)fVise;
            var voiceParam = GetParam(Vrc3DefaultParams.Voice);
            voiceParam.Set(this, vise == 0 ? 0f : 1f);
            SetViseVisual(vise);
        }

        private void OnEditorPauseChange(bool pause, Vrc3Warning warning)
        {
            if (pause) TryAddWarning(warning);
            else TryRemoveWarning(warning);
        }

        private void OnSeatedChange(Vrc3Param param, float seated) => _layers[VRCAvatarDescriptor.AnimLayerType.Sitting].Weight.Set(seated);

        private void SetAvatarCulled(bool culled)
        {
            _isCulled = culled;
            if (!culled) DestroyDiamond();
            else CreateDiamond(ModuleVrc3Styles.CullingDiamond);
            if (AvatarAnimator) AvatarAnimator.enabled = !culled;
            foreach (var animator in _animators.Where(animator => animator)) animator.enabled = !culled;
            foreach (var renderer in _renderers.Where(renderer => renderer)) renderer.enabled = !culled;
        }

        private void DestroyDiamond()
        {
            if (!_cullingDiamond) return;
            UnityEngine.Object.DestroyImmediate(_cullingDiamond);
        }

        private void CreateDiamond(GameObject diamondObject)
        {
            if (!diamondObject) return;
            _cullingDiamond = UnityEngine.Object.Instantiate(diamondObject, Avatar.transform);
            _cullingDiamond.hideFlags = HideFlags.HideInHierarchy | HideFlags.HideInInspector;
            _cullingDiamond.transform.localScale = Vector3.one * (_baseHeight / CullingDiamondReferenceEyeHeight);
            _cullingDiamond.transform.localPosition = new Vector3(0, _baseHeight * 0.5f + CullingDiamondYOffset, 0);
        }

        /* ╭────────────────────────────╮ *
         * │           Params           │ *
         * ╰────────────────────────────╯ */

        private void InitParams(VRCExpressionParameters parameters)
        {
            Params.Clear();
            _syncParams.Clear();
            foreach (var (nameString, parameter) in Vrc3DefaultParams.Parameters)
                if (!Params.ContainsKey(nameString))
                    Params[nameString] = new Vrc3Param(parameter, parameter.SyncType);

            if (parameters)
                foreach (var parameter in parameters.parameters)
                    if (!Params.ContainsKey(parameter.name))
                        Params[parameter.name] = new Vrc3Param(parameter);

            foreach (var pair in _layers)
            foreach (var (parameter, index) in pair.Value.Parameters.Select((parameter, i) => (parameter, i)))
                if (Params.TryGetValue(parameter.name, out var param)) param.Subscribe(pair.Value.Playable, index);
                else Params[parameter.name] = new Vrc3Param(parameter.name, parameter.type, pair.Value.Playable, index);

            if (parameters)
                foreach (var parameter in parameters.parameters)
                    Params[parameter.name].InternalSet(parameter.defaultValue);

            if (Settings.loadStored) TryAddWarning(InitStored(Pipeline?.blueprintId));

            foreach (var param in Params.Values.Where(param => param.Sync != Vrc3DefaultParams.SyncType.No)) _syncParams.Add(param);
            FilterParam();
        }

        private Vrc3Warning InitStored(string blueprintId)
        {
            if (string.IsNullOrEmpty(blueprintId)) return null;
            var localString = GestureManagerSettings.UserPath(Settings.userIndex);
            if (localString == null) return null;
            var fileString = Path.Combine(localString, blueprintId);
            if (!File.Exists(fileString)) return Vrc3Warning.InitLoadUnexisting;
            var file = AvatarFile.LoadData(File.ReadAllText(fileString));
            if (file == null) return Vrc3Warning.InitLoadJsonError;
            foreach (var parameters in file.animationParameters) GetParam(parameters.name)?.InternalSet(parameters.value);
            return null;
        }

        public Vrc3Param GetParam(string paramName)
        {
            if (paramName == null) return null;
            Params.TryGetValue(paramName, out var param);
            return param;
        }

        private static bool IsBroken(KeyValuePair<VRCAvatarDescriptor.AnimLayerType, LayerData> pair) => IsBroken(pair.Value);

        private static bool IsBroken(LayerData layerData) => !layerData.Empty && !IsValid(layerData.Playable);

        internal static bool IsValid(AnimatorControllerPlayable playable) => playable.IsValid() && !playable.GetInput(0).IsNull();

        private static string NameOf(UnityEngine.Object o) => AssetDatabase.GetAssetPath(o);

        private static void ScaleCloth(Cloth cloth)
        {
            if (!cloth.enabled || !cloth.gameObject.activeInHierarchy) return;
            cloth.coefficients = cloth.coefficients;
        }

        private static void ReloadScene()
        {
            var activeScene = SceneManager.GetActiveScene();
            LoadScene(activeScene.buildIndex, LoadSceneMode.Single, OnSceneReload);
        }

        private static void OnSceneReload(Scene scene, LoadSceneMode mode)
        {
            var manager = VRC.Tools.FindSceneObjectsOfTypeAll<GestureManager>().FirstOrDefault();
            GestureManagerEditor.CreateAndPing(manager);
        }

        private static void LoadScene(int sceneBuildIndex, LoadSceneMode mode, Action<Scene, LoadSceneMode> onLoad)
        {
            SceneManager.sceneLoaded += SceneLoaded;
            SceneManager.LoadScene(sceneBuildIndex, mode);
            return;

            void SceneLoaded(Scene scene, LoadSceneMode m)
            {
                SceneManager.sceneLoaded -= SceneLoaded;
                onLoad(scene, m);
            }
        }

        private static bool CheckIntegrity(FileInfo file1, FileInfo file2)
        {
            if (file1.Length != file2.Length) return false;

            using var stream1 = file1.OpenRead();
            using var stream2 = file2.OpenRead();
            for (var i = 0; i < file1.Length; i++)
                if (stream1.ReadByte() != stream2.ReadByte())
                    return false;

            return true;
        }

        private static void ShowError(Vrc3VisualRender menu)
        {
            menu.StopRendering();
            GUILayout.Label("Radial Menu", GestureManagerStyles.GuiHandTitle);
            using (new GmgLayoutHelper.GuiBackground(Color.red))
            using (new GUILayout.VerticalScope(SizeOptions))
            using (new GmgLayoutHelper.FlexibleScope())
            using (new GUILayout.VerticalScope(EditorStyles.helpBox))
            {
                GUILayout.Space(3);
                using (new GUILayout.VerticalScope())
                using (new GmgLayoutHelper.FlexibleScope())
                {
                    GUILayout.Label("An Animator Controller changed during the simulation!", GestureManagerStyles.TextError);
                    GUILayout.FlexibleSpace();
                    using (new GUILayout.HorizontalScope())
                    using (new GmgLayoutHelper.FlexibleScope())
                    {
                        GUI.backgroundColor = RadialMenuUtility.Colors.RestartButton;
                        if (GmgLayoutHelper.DebugButton("Click to reload scene")) ReloadScene();
                    }
                }
            }
        }

        private static void SetBlendShapeWeight(SkinnedMeshRenderer skinnedMesh, string name, float weight)
        {
            var intIndex = skinnedMesh.sharedMesh.GetBlendShapeIndex(name);
            if (intIndex != -1) skinnedMesh.SetBlendShapeWeight(intIndex, weight);
        }

        public void ParamFilterSearch()
        {
            if (_paramFilter == (_paramFilter = GmgLayoutHelper.SearchBar(_paramFilter))) return;
            FilterParam();
        }

        internal void TryAddWarning(Vrc3Warning warning)
        {
            if (warning == null || _warnings.Contains(warning)) return;
            _warnings.Add(warning);
        }

        internal void TryRemoveWarning(Vrc3Warning warning) => _warnings.Remove(warning);

        private void FilterParam()
        {
            UserFilteredParams = Params.Where(ParamMatch).Where(IsUserParam).OrderBy(pair => pair.Value.Type).ThenBy(pair => pair.Value.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(pair => pair.Key, pair => pair.Value);
            VrcFilteredParams = Params.Where(ParamMatch).Where(IsVrcParam).OrderBy(pair => pair.Value.Type).ThenBy(pair => pair.Value.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(pair => pair.Key, pair => pair.Value);
        }

        private static bool TryGetFirst<T>(IEnumerable<T> enumerable, Func<T, bool> predicate, out T first) => !(first = enumerable.FirstOrDefault(predicate))?.Equals(default(T)) ?? true;

        private bool ParamMatch(KeyValuePair<string, Vrc3Param> pair) => string.IsNullOrEmpty(_paramFilter) || pair.Key.IndexOf(_paramFilter, StringComparison.OrdinalIgnoreCase) >= 0;

        private DynamicsUsageFlags ContactFlagsFor(bool isRemote, ContactBase c) => isRemote && c.localOnly ? DynamicsUsageFlags.Nothing : _default[c];

        private static bool IsUserParam(KeyValuePair<string, Vrc3Param> pair) => !Vrc3DefaultParams.Parameters.ContainsKey(pair.Key);

        private static bool IsVrcParam(KeyValuePair<string, Vrc3Param> pair) => Vrc3DefaultParams.Parameters.ContainsKey(pair.Key);

        /* ╭────────────────────────────╮ *
         * │        VRChat Hooks        │ *
         * ╰────────────────────────────╯ */

        private void StartVrcHooks()
        {
            if (_hooked) return;
            AvatarDynamicReset.ReinstallAvatarColliders(this);

            EditorApplication.pauseStateChanged += OnEditorPauseChange;
            OnEditorPauseChange(EditorApplication.isPaused, Vrc3Warning.PausedEditor);

            ContactBase.OnInitialize += ContactBaseInit;
            VRCPhysBoneBase.OnInitialize += PhysBoneBaseInit;
            VRCRaycast.OnInitializeParameters += RaycastInit;

            VRC_AnimatorPlayAudio.Initialize += AnimatorPlayAudioInit;
            VRC_AnimatorLayerControl.Initialize += AnimatorLayerControlInit;
            VRC_PlayableLayerControl.Initialize += PlayableLayerControlInit;
            VRC_AnimatorTrackingControl.Initialize += AnimatorTrackingControlInit;
            VRC_AnimatorLocomotionControl.Initialize += AnimatorLocomotionControlInit;
            VRC_AnimatorTemporaryPoseSpace.Initialize += AnimatorTemporaryPoseSpaceInit;

            VRC_AvatarParameterDriver.OnApplySettings += AvatarParameterDriverSettings;

            _hooked = true;
        }

        private void StopVrcHooks()
        {
            if (!_hooked) return;

            EditorApplication.pauseStateChanged -= OnEditorPauseChange;

            ContactBase.OnInitialize -= ContactBaseInit;
            VRCPhysBoneBase.OnInitialize -= PhysBoneBaseInit;
            VRCRaycast.OnInitializeParameters -= RaycastInit;

            VRC_AnimatorPlayAudio.Initialize -= AnimatorPlayAudioInit;
            VRC_AnimatorLayerControl.Initialize -= AnimatorLayerControlInit;
            VRC_PlayableLayerControl.Initialize -= PlayableLayerControlInit;
            VRC_AnimatorTrackingControl.Initialize -= AnimatorTrackingControlInit;
            VRC_AnimatorLocomotionControl.Initialize -= AnimatorLocomotionControlInit;
            VRC_AnimatorTemporaryPoseSpace.Initialize -= AnimatorTemporaryPoseSpaceInit;

            VRC_AvatarParameterDriver.OnApplySettings -= AvatarParameterDriverSettings;

            _hooked = false;
        }

        /* ╭────────────────────────────╮ *
         * │     Vrc Hooks (Static)     │ *
         * ╰────────────────────────────╯ */

        private void AnimatorPlayAudioInit(VRC_AnimatorPlayAudio animatorPlayAudio)
        {
            animatorPlayAudio.EnterState += AnimatorPlayAudioEnterState;
            animatorPlayAudio.ExitState += AnimatorPlayAudioExitState;
        }

        private void AnimatorLayerControlInit(VRC_AnimatorLayerControl animatorLayerControl) => animatorLayerControl.ApplySettings += AnimatorLayerControlSettings;

        private void PlayableLayerControlInit(VRC_PlayableLayerControl playableLayerControl) => playableLayerControl.ApplySettings += PlayableLayerControlSettings;

        private void AnimatorTrackingControlInit(VRC_AnimatorTrackingControl animatorTrackingControl) => animatorTrackingControl.ApplySettings += AnimatorTrackingControlSettings;

        private void AnimatorLocomotionControlInit(VRC_AnimatorLocomotionControl animatorLocomotionControl) => animatorLocomotionControl.ApplySettings += AnimatorLocomotionControlSettings;

        private void AnimatorTemporaryPoseSpaceInit(VRC_AnimatorTemporaryPoseSpace animatorTemporaryPoseSpace) => animatorTemporaryPoseSpace.ApplySettings += AnimatorTemporaryPoseSpaceSettings;

        /* ╭────────────────────────────╮ *
         * │    Vrc Hooks (Dynamics)    │ *
         * ╰────────────────────────────╯ */

        private void AnimatorPlayAudioEnterState(VRC_AnimatorPlayAudio audio, Animator animator)
        {
            if (!_hooked || !_animators.Contains(animator)) return;

            var source = !audio.Source ? audio.Source = Avatar.transform.Find(audio.SourcePath)?.GetComponent<AudioSource>() : audio.Source;
            if (!source) return;

            if (audio.StopOnEnter) source.Stop();
            if (audio.PlayOnEnter) AudioSourcePlayAudio(source, audio, audio.DelayInSeconds);
        }

        private void AnimatorPlayAudioExitState(VRC_AnimatorPlayAudio audio, Animator animator)
        {
            if (!_hooked || !_animators.Contains(animator)) return;

            var source = !audio.Source ? audio.Source = Avatar.transform.Find(audio.SourcePath)?.GetComponent<AudioSource>() : audio.Source;
            if (!source) return;

            if (audio.StopOnExit) source.Stop();
            if (audio.PlayOnExit) AudioSourcePlayAudio(source, audio);
        }

        private void AnimatorLayerControlSettings(VRC_AnimatorLayerControl control, Animator animator)
        {
            if (!_hooked || !_animators.Contains(animator)) return;

            _layers[ModuleVrc3Styles.Data.AnimatorToLayer[control.playable]].Weight.Start(control);
        }

        private void PlayableLayerControlSettings(VRC_PlayableLayerControl control, Animator animator)
        {
            if (!_hooked || !_animators.Contains(animator)) return;

            _layers[ModuleVrc3Styles.Data.PlayableToLayer[control.layer]].Weight.Start(control);
        }

        private void AvatarParameterDriverSettings(VRC_AvatarParameterDriver driver, Animator animator)
        {
            if (!_hooked || !_animators.Contains(animator)) return;
            if (driver.localOnly && Settings.isRemote) return;

            foreach (var parameter in driver.parameters)
            {
                var param = GetParam(parameter.name);
                if (param == null) continue;

                switch (parameter.type)
                {
                    case VRC_AvatarParameterDriver.ChangeType.Set:
                        param.SetFromDriver(this, parameter.value, driver);
                        break;
                    case VRC_AvatarParameterDriver.ChangeType.Add:
                        param.Add(this, parameter.value);
                        break;
                    case VRC_AvatarParameterDriver.ChangeType.Copy:
                        param.Copy(this, GetParam(parameter.source)?.AapValue() ?? 0f, parameter.convertRange, parameter.sourceMin, parameter.sourceMax, parameter.destMin, parameter.destMax);
                        break;
                    case VRC_AvatarParameterDriver.ChangeType.Random:
                        param.Random(this, parameter.valueMin, parameter.valueMax, parameter.chance);
                        break;
                    default: continue;
                }
            }
        }

        private void AnimatorTrackingControlSettings(VRC_AnimatorTrackingControl control, Animator animator)
        {
            if (!_hooked || !_animators.Contains(animator)) return;
            const VRC_AnimatorTrackingControl.TrackingType noChange = VRC_AnimatorTrackingControl.TrackingType.NoChange;

            if (control.trackingHip != noChange) TrackingControls["Hip"] = control.trackingHip;
            if (control.trackingHead != noChange) TrackingControls["Head"] = control.trackingHead;
            if (control.trackingEyes != noChange) TrackingControls["Eye & Eyelid"] = control.trackingEyes;
            if (control.trackingMouth != noChange) TrackingControls["Mouth & Jaw"] = control.trackingMouth;
            if (control.trackingLeftHand != noChange) TrackingControls["Left Hand"] = control.trackingLeftHand;
            if (control.trackingLeftFoot != noChange) TrackingControls["Left Foot"] = control.trackingLeftFoot;
            if (control.trackingRightHand != noChange) TrackingControls["Right Hand"] = control.trackingRightHand;
            if (control.trackingRightFoot != noChange) TrackingControls["Right Foot"] = control.trackingRightFoot;
            if (control.trackingLeftFingers != noChange) TrackingControls["Left Fingers"] = control.trackingLeftFingers;
            if (control.trackingRightFingers != noChange) TrackingControls["Right Fingers"] = control.trackingRightFingers;
        }

        private void AnimatorLocomotionControlSettings(VRC_AnimatorLocomotionControl control, Animator animator)
        {
            if (!_hooked || !_animators.Contains(animator)) return;

            LocomotionDisabled = control.disableLocomotion;
        }

        private void AnimatorTemporaryPoseSpaceSettings(VRC_AnimatorTemporaryPoseSpace poseSpace, Animator animator)
        {
            if (!_hooked || !_animators.Contains(animator)) return;

            PoseSpace = poseSpace.enterPoseSpace;
        }

        /* ╭────────────────────────────╮ *
         * │     Vrc Hooks (Helper)     │ *
         * ╰────────────────────────────╯ */

        private bool ContactBaseInit(ContactBase contactBase)
        {
            var animator = contactBase.GetComponentInParent<Animator>(includeInactive: true);
            if (!_hooked || !animator || !_animators.Contains(animator)) return true;

            switch (contactBase)
            {
                case ContactReceiver receiver:
                    ReceiverBaseSetup(receiver);
                    return true;
                case ContactSender sender:
                    SenderBaseSetup(sender);
                    return true;
                default: return true;
            }
        }

        private void ReceiverBaseSetup(ContactReceiver receiver)
        {
            Receivers.Add(receiver);
            _default[receiver] = receiver.contentTypes;
            receiver.paramAccess = ParamAccess(receiver.parameter);
            receiver.contentTypes = ContactFlagsFor(Settings.isRemote, receiver);
            if (!string.IsNullOrWhiteSpace(receiver.parameter)) ReceiverAdvancedContactSetup(receiver);
        }

        private void ReceiverAdvancedContactSetup(ContactReceiver receiver)
        {
            if (receiver.HasAdvancedParameter(param: ContactReceiver.AdvancedParameter.SenderType))
                receiver.param_SenderType = ParamAccess(receiver.parameter + ContactReceiver.PARAM_SENDER_TYPE);
            if (receiver.HasAdvancedParameter(param: ContactReceiver.AdvancedParameter.SenderLocalPosition))
                (receiver.param_SenderLocalPositionX, receiver.param_SenderLocalPositionY, receiver.param_SenderLocalPositionZ) = (
                    ParamAccess(receiver.parameter + ContactReceiver.PARAM_SENDER_LOCAL_POSITION_X),
                    ParamAccess(receiver.parameter + ContactReceiver.PARAM_SENDER_LOCAL_POSITION_Y),
                    ParamAccess(receiver.parameter + ContactReceiver.PARAM_SENDER_LOCAL_POSITION_Z));
            if (receiver.HasAdvancedParameter(param: ContactReceiver.AdvancedParameter.SenderLossyScale))
                (receiver.param_SenderLossyScaleX, receiver.param_SenderLossyScaleY, receiver.param_SenderLossyScaleZ) = (
                    ParamAccess(receiver.parameter + ContactReceiver.PARAM_SENDER_LOSSY_SCALE_X),
                    ParamAccess(receiver.parameter + ContactReceiver.PARAM_SENDER_LOSSY_SCALE_Y),
                    ParamAccess(receiver.parameter + ContactReceiver.PARAM_SENDER_LOSSY_SCALE_Z));
            if (receiver.HasAdvancedParameter(param: ContactReceiver.AdvancedParameter.SenderVelocity))
                (receiver.param_SenderVelocityX, receiver.param_SenderVelocityY, receiver.param_SenderVelocityZ, receiver.param_SenderVelocityMagnitude) = (
                    ParamAccess(receiver.parameter + ContactReceiver.PARAM_SENDER_VELOCITY_X),
                    ParamAccess(receiver.parameter + ContactReceiver.PARAM_SENDER_VELOCITY_Y),
                    ParamAccess(receiver.parameter + ContactReceiver.PARAM_SENDER_VELOCITY_Z),
                    ParamAccess(receiver.parameter + ContactReceiver.PARAM_SENDER_VELOCITY_MAGNITUDE));
            if (receiver.HasAdvancedParameter(param: ContactReceiver.AdvancedParameter.PointSeparation))
                receiver.param_PointSeparation = ParamAccess(receiver.parameter + ContactReceiver.PARAM_POINT_SEPARATION);
            if (receiver.HasAdvancedParameter(param: ContactReceiver.AdvancedParameter.ProximitySpeed) && receiver.receiverType == ContactReceiver.ReceiverType.Proximity)
                receiver.param_ProximitySpeed = ParamAccess(receiver.parameter + ContactReceiver.PARAM_PROXIMITY_SPEED);
            if (receiver.HasAdvancedParameter(param: ContactReceiver.AdvancedParameter.CollisionTags) && receiver.collisionTags != null) ReceiverCollisionTagsSetup(receiver);
        }

        private void ReceiverCollisionTagsSetup(ContactReceiver receiver)
        {
            receiver.param_CollisionTagsEnabledSet = new HashSet<string>();
            receiver.param_CollisionTags = new Dictionary<string, IAnimParameterAccess>();
            foreach (var tString in receiver.collisionTags.Where(tString => !string.IsNullOrWhiteSpace(tString)))
                receiver.param_CollisionTags[tString] = ParamAccess(receiver.parameter + ContactReceiver.PARAM_COLLISION_TAG_PREFIX + tString);
        }

        private void SenderBaseSetup(ContactSender sender)
        {
            _senders.Add(sender);
            _default[sender] = sender.contentTypes;
            sender.contentTypes = ContactFlagsFor(Settings.isRemote, sender);
        }

        private void HeadChopBaseSetup(VRCHeadChop headChop) => _headChops.Add(headChop);

        private void RaycastBaseSetup(VRCRaycast raycast)
        {
            raycast.param_Distance = ParamAccess(raycast.Parameter + VRCRaycast.PARAM_DISTANCE);
            raycast.param_Ratio = ParamAccess(raycast.Parameter + VRCRaycast.PARAM_RATIO);
            raycast.param_Hit = ParamAccess(raycast.Parameter + VRCRaycast.PARAM_HIT);
        }

        private void AudioSourcePlayAudio(AudioSource source, VRC_AnimatorPlayAudio audio, float delayValue = 0f)
        {
            delayValue = Mathf.Clamp(delayValue, 0, 60);

            if (audio.ShouldApplyLoop) source.loop = audio.Loop;
            if (audio.ShouldApplyClip) source.clip = NextClip(audio, NextIndex(audio, audio.Clips.Length));
            if (audio.ShouldApplyPitch) source.pitch = UnityEngine.Random.Range(audio.Pitch.x, audio.Pitch.y);
            if (audio.ShouldApplyVolume) source.volume = UnityEngine.Random.Range(audio.Volume.x, audio.Volume.y);

            source.PlayDelayed(delayValue);
        }

        private static AudioClip NextClip(VRC_AnimatorPlayAudio audio, int index) => (audio.playbackIndex = index) < audio.Clips.Length ? audio.Clips[audio.playbackIndex] : null;

        private int NextIndex(VRC_AnimatorPlayAudio audio, int length) => audio.PlaybackOrder switch
        {
            VRC_AnimatorPlayAudio.Order.UniqueRandom => (audio.playbackIndex + UnityEngine.Random.Range(1, length)) % (length == 0 ? 1 : length),
            VRC_AnimatorPlayAudio.Order.Roundabout => (audio.playbackIndex + 1) % (length == 0 ? 1 : length),
            VRC_AnimatorPlayAudio.Order.Parameter => GetParam(audio.ParameterName)?.IntValue() ?? 0,
            VRC_AnimatorPlayAudio.Order.Random => UnityEngine.Random.Range(0, length),
            _ => audio.playbackIndex
        };

        private void RendererBaseSetup(Renderer renderer) => _renderers.Add(renderer);

        private void ClothBaseSetup(Cloth cloth) => _cloths.Add(cloth);

        private void AnimatorBaseSetup(Animator animator)
        {
            _animators.Add(animator);
            if (!animator.enabled) return;
            animator.Rebind();
        }

        private void PhysBoneBaseInit(VRCPhysBoneBase vrcPhysBoneBase)
        {
            var animator = vrcPhysBoneBase.GetComponentInParent<Animator>(includeInactive: true);
            if (!_hooked || !animator || !_animators.Contains(animator)) return;

            PhysBoneBaseSetup(vrcPhysBoneBase);
        }

        private void RaycastInit(VRCRaycast vrcRaycast)
        {
            var animator = vrcRaycast.GetComponentInParent<Animator>(includeInactive: true);
            if (!_hooked || !animator || !_animators.Contains(animator)) return;

            RaycastBaseSetup(vrcRaycast);
        }

        private void PhysBoneBaseSetup(VRCPhysBoneBase vrcPhysBoneBase)
        {
            vrcPhysBoneBase.param_IsGrabbed = ParamAccess(vrcPhysBoneBase.parameter + VRCPhysBoneBase.PARAM_ISGRABBED);
            vrcPhysBoneBase.param_IsPosed = ParamAccess(vrcPhysBoneBase.parameter + VRCPhysBoneBase.PARAM_ISPOSED);
            vrcPhysBoneBase.param_Stretch = ParamAccess(vrcPhysBoneBase.parameter + VRCPhysBoneBase.PARAM_STRETCH);
            vrcPhysBoneBase.param_Squish = ParamAccess(vrcPhysBoneBase.parameter + VRCPhysBoneBase.PARAM_SQUISH);
            vrcPhysBoneBase.param_Angle = ParamAccess(vrcPhysBoneBase.parameter + VRCPhysBoneBase.PARAM_ANGLE);
            _physBones.Add(vrcPhysBoneBase);
        }

        internal struct LayerData
        {
            internal AnimatorControllerParameter[] Parameters;
            internal AnimatorControllerPlayable Playable;
            internal AnimatorControllerWeight Weight;
            internal bool Empty;
        }
    }
}
#endif