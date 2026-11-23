using MissionLibrary.Controller.Camera;
using MissionLibrary.Event;
using MissionSharedLibrary.Utilities;
using RTSCamera.CampaignGame.Behavior;
using RTSCamera.Config;
using RTSCamera.Config.HotKey;
using RTSCamera.Logic;
using RTSCamera.Logic.SubLogic;
using System;
using System.Linq;
using System.Reflection;
using TaleWorlds.Core;
using TaleWorlds.Engine;
using TaleWorlds.Engine.GauntletUI;
using TaleWorlds.InputSystem;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;
using TaleWorlds.MountAndBlade.Missions.Handlers;
using TaleWorlds.MountAndBlade.View.MissionViews;
using TaleWorlds.MountAndBlade.View.Screens;
using TaleWorlds.ScreenSystem;
using MathF = TaleWorlds.Library.MathF;

namespace RTSCamera.View
{
    public class FlyCameraMissionView : MissionView, ICameraModeLogic, ICameraController
    {
        private const double ReferenceCameraFps = 120.0;
        private const double ReferenceMovementRetention = 1.0 - 10.0 / ReferenceCameraFps;
        private const double ReferenceCoastingTime = ReferenceMovementRetention / ((1.0 - ReferenceMovementRetention) * ReferenceCameraFps);
        private const double RotationRetentionPerSecond = 0.000001;
        private static readonly double ReferenceRotationRelease = 1.0 - Math.Pow(RotationRetentionPerSecond, 1.0 / ReferenceCameraFps);
        private static readonly double TotalRotationPerInput = 1.0 / ReferenceRotationRelease;
        private static readonly double PendingRotationScale = (1.0 - ReferenceRotationRelease) / ReferenceRotationRelease;

        private static readonly FieldInfo CameraAddedElevation =
            typeof(MissionScreen).GetField("_cameraAddedElevation", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly MethodInfo SetLastFollowedAgent =
            typeof(MissionScreen).GetProperty("LastFollowedAgent")?.GetSetMethod(true);
        private static readonly Action<MissionScreen, float> SetCameraBearing = CreateCameraAngleSetter("CameraBearing");
        private static readonly Action<MissionScreen, float> SetCameraElevation = CreateCameraAngleSetter("CameraElevation");

        private static readonly FieldInfo CameraSpecialCurrentAddedElevation =
            typeof(MissionScreen).GetField("_cameraSpecialCurrentAddedElevation", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo CameraSpecialCurrentAddedBearing =
            typeof(MissionScreen).GetField("_cameraSpecialCurrentAddedBearing", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo CameraBearingDelta =
            typeof(MissionScreen).GetField("_cameraBearingDelta", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo CameraElevationDelta =
            typeof(MissionScreen).GetField("_cameraElevationDelta", BindingFlags.Instance | BindingFlags.NonPublic);


        private RTSCameraConfig _config;
        private RTSCameraLogic _rtsCameraLogic;
        private SwitchFreeCameraLogic _freeCameraLogic;

        public ElevatedCameraSubView ElevatedCameraSubView;
        public static FlyCameraMissionView Instance;

        private readonly int _shiftSpeedMultiplier = 3;
        private Vec3 _cameraSpeed;
        private float _cameraSpeedMultiplier;
        private bool _cameraSmoothMode;
        private float _cameraHeightToAdd;
        private float _cameraHeightLimit;
        private float? _previousHeightToTerrain;
        private readonly bool _classicMode = true;
        private bool _levelToEdge;
        private bool _lockToAgent;
        private GauntletLayer _showControlHintLayer;
        private GauntletMovieIdentifier _showControlHintMovie;
        private ShowControlHintVM _showControlHintVM;

        private float _cameraDistanceLimitVerticalScale = 1.5f;

        public bool LockToAgent
        {
            get => _lockToAgent;
            set
            {
                if (value == _lockToAgent)
                    return;
                _forceMove = false;
                _lockToAgent = value;
                if (_lockToAgent)
                {
                    if (MissionScreen.LastFollowedAgent != null && MissionScreen.LastFollowedAgent.Team == Mission.PlayerTeam)
                    {
                        _showControlHintVM.SetShowText(true, true, MissionScreen.LastFollowedAgent.Name);
                    }
                }
                else if ((_freeCameraLogic == null || !_freeCameraLogic.IsSpectatorCamera))
                {
                    DisableControlHint();
                }
            }
        }

        public Formation FocusedFormation { get; set; } = null;
        private Vec3? _currentPositionLookingAt = null;
        private float _lookingDistance = 10f;
        private float _lookingDistanceToAdd = 0f;

        private bool _forceMove;
        private Vec3 _forceMoveVec;
        private float _forceMoveInvertedProgress;

        private float _cameraBearingDelta;
        private float _cameraElevationDelta;
        private float _viewAngle = 65.0f;
        public float CameraBearing { get; private set; }

        public float CameraElevation { get; private set; }

        public float ViewAngle
        {
            get => _viewAngle;
            set
            {
                _viewAngle = value;
                if (_freeCameraLogic == null || !_freeCameraLogic.IsSpectatorCamera || LockToAgent)
                    return;
                UpdateViewAngle();
            }
        }

        public float Zoom { get; set; } = 1.0f;

        // legacy.
        public bool CameraRotateSmoothMode = true;
        public bool SmoothRotationMode
        {
            get => CameraRotateSmoothMode;
            set => CameraRotateSmoothMode = value;
        }

        // legacy
        public float CameraSpeedFactor = 1;

        // legacy
        public float CameraVerticalSpeedFactor = 1;

        public float MovementSpeedFactor
        {
            get => CameraSpeedFactor;
            set => CameraSpeedFactor = value;
        }
        public float VerticalMovementSpeedFactor
        {
            get => CameraVerticalSpeedFactor;
            set => CameraVerticalSpeedFactor = value;
        }

        public float DepthOfFieldDistance
        {
            get => _depthOfFieldDistance;
            set
            {
                _depthOfFieldDistance = value;
                if (_freeCameraLogic == null || !_freeCameraLogic.IsSpectatorCamera || LockToAgent)
                    return;
                UpdateDof();
            }
        }

        public float DepthOfFieldStart
        {
            get => _depthOfFieldStart;
            set
            {
                _depthOfFieldStart = value;
                if (_freeCameraLogic == null || !_freeCameraLogic.IsSpectatorCamera || LockToAgent)
                    return;
                UpdateDof();
            }
        }

        public float DepthOfFieldEnd
        {
            get => _depthOfFieldEnd;
            set
            {
                _depthOfFieldEnd = value;
                if (_freeCameraLogic == null || !_freeCameraLogic.IsSpectatorCamera || LockToAgent)
                    return;
                UpdateDof();
            }
        }

        private float _depthOfFieldDistance;
        private float _depthOfFieldStart;
        private float _depthOfFieldEnd;

        //public float CameraBearing => MissionScreen.CameraBearing;

        //public float CameraElevation => MissionScreen.CameraElevation;

        public Camera CombatCamera => MissionScreen.CombatCamera;

        public Vec3 CameraPosition { get; set; }
        public float RollAngle { get; set; }

        public FlyCameraMissionView()
        {
            ACameraControllerManager.Get().Instance = this;
        }

        public void FocusOnAgent(Agent agent)
        {
            FocusOnFormation(null);
            var wasLockedToAgent = MissionScreen.LastFollowedAgent != null;
            var shouldSmoothMove = MissionScreen.LastFollowedAgent != agent;
            LockToAgent = true;
            typeof(MissionScreen).GetProperty("LastFollowedAgent")?.SetValue(MissionScreen, agent);
            if (!_freeCameraLogic.IsSpectatorCamera)
            {
                _freeCameraLogic.SwitchCamera();
            }
            if (shouldSmoothMove)
            {
                Utility.SmoothMoveToAgent(MissionScreen, true, false, wasLockedToAgent);
            }
        }

        public void FocusOnFormation(Formation formation)
        {
            if (formation != null && LockToAgent)
            {
                LeaveFromAgent();
            }
            FocusedFormation = formation;
            _currentPositionLookingAt = null;
            
        }

        private void LeaveFromAgent()
        {
            LockToAgent = false;
            CameraPosition = MissionScreen.CombatCamera.Frame.origin;
            CameraBearing = MissionScreen.CameraBearing +
                (float?)CameraSpecialCurrentAddedBearing?.GetValue(MissionScreen) ?? 0;
            CameraElevation = MissionScreen.CameraElevation +
                (float)(CameraSpecialCurrentAddedElevation?.GetValue(MissionScreen) ?? 0) +
                (float)(CameraAddedElevation?.GetValue(MissionScreen) ?? 0);
            CameraBearingDelta?.SetValue(MissionScreen, 0);
            CameraElevationDelta?.SetValue(MissionScreen, 0);
            SetLastFollowedAgent?.Invoke(MissionScreen, new object[] { null });
            MissionScreen.LastFollowedAgentVisuals = null;
            _previousHeightToTerrain = null;
        }

        private void LeaveFromAgentOnAgentRemoved()
        {
            // Fix crash in tournament after watching a round and lock to an agent using "LockToAgent".
            //LockToAgent = false;
            CameraPosition = MissionScreen.CombatCamera.Frame.origin;
            CameraBearing = MissionScreen.CameraBearing +
                (float?)CameraSpecialCurrentAddedBearing?.GetValue(MissionScreen) ?? 0;
            CameraElevation = MissionScreen.CameraElevation +
                (float)(CameraSpecialCurrentAddedElevation?.GetValue(MissionScreen) ?? 0) +
                (float)(CameraAddedElevation?.GetValue(MissionScreen) ?? 0);
            CameraBearingDelta?.SetValue(MissionScreen, 0);
            CameraElevationDelta?.SetValue(MissionScreen, 0);
            _previousHeightToTerrain = null;
        }

        public override void OnBehaviorInitialize()
        {
            base.OnBehaviorInitialize();

            Instance = this;
        }

        public override void OnMissionScreenInitialize()
        {
            base.OnMissionScreenInitialize();
            _cameraSpeed = Vec3.Zero;
            _cameraSpeedMultiplier = 1f;
            _cameraHeightToAdd = 0.0f;
            _cameraHeightLimit = 0.0f;
            _cameraSmoothMode = true;
            ViewOrderPriority = 1;

            _config = RTSCameraConfig.Get();
            _rtsCameraLogic = Mission.GetMissionBehavior<RTSCameraLogic>();
            _freeCameraLogic = _rtsCameraLogic.SwitchFreeCameraLogic;
            ElevatedCameraSubView = new ElevatedCameraSubView(_rtsCameraLogic);
            ElevatedCameraSubView.OnMissionScreenInitialize();

            var movieName = "RTSCameraShowControlHint";
            _showControlHintVM = new ShowControlHintVM(Mission.GetMissionBehavior<SiegeDeploymentHandler>() == null);
            _showControlHintLayer = new GauntletLayer(movieName, ViewOrderPriority);
            _showControlHintMovie = _showControlHintLayer.LoadMovie(movieName, _showControlHintVM);
            _showControlHintLayer.InputRestrictions.SetInputRestrictions(false, InputUsageMask.Invalid);
            MissionScreen.AddLayer(_showControlHintLayer);

            MissionEvent.ToggleFreeCamera += OnToggleFreeCamera;

            MissionScreen.OnSpectateAgentFocusIn += MissionScreenOnSpectateAgentFocusIn;
            MissionScreen.OnSpectateAgentFocusOut += MissionScreenOnSpectateAgentFocusOut;
        }

        public override void OnMissionScreenFinalize()
        {
            base.OnMissionScreenFinalize();

            if (_showControlHintMovie != null)
            {
                _showControlHintLayer.ReleaseMovie(_showControlHintMovie);
            }
            MissionScreen.RemoveLayer(_showControlHintLayer);
            _showControlHintMovie = null;

            MissionScreen.OnSpectateAgentFocusIn -= MissionScreenOnSpectateAgentFocusIn;
            MissionScreen.OnSpectateAgentFocusOut -= MissionScreenOnSpectateAgentFocusOut;

            ElevatedCameraSubView.OnMissionScreenFinalize();
        }

        public override void OnRemoveBehavior()
        {
            base.OnRemoveBehavior();
            _showControlHintLayer = null;
            _showControlHintVM = null;

            MissionEvent.ToggleFreeCamera -= OnToggleFreeCamera;
            _freeCameraLogic = null;
            _config = null;

            ACameraControllerManager.Get().Clear();
            Instance = null;
        }

        public override void OnMissionScreenTick(float dt)
        {
            base.OnMissionScreenTick(dt);

            ElevatedCameraSubView.OnMissionScreenTick(dt);
        }

        public override bool UpdateOverridenCamera(float dt)
        {
            if (_freeCameraLogic == null || !_freeCameraLogic.IsSpectatorCamera || LockToAgent)
                return base.UpdateOverridenCamera(dt);

            UpdateFlyCamera(dt);
            return true;
        }

        public SpectatorCameraTypes GetMissionCameraLockMode(bool lockedToMainPlayer)
        {
            // Fix crash when game is closed directly.
            if (Mission == null)
                return SpectatorCameraTypes.Free;
            ICameraModeLogic otherCameraModeLogic =
                Mission.MissionBehaviors.FirstOrDefault(
                        b => !(b is FlyCameraMissionView) && b is ICameraModeLogic) as
                    ICameraModeLogic;
            if (_freeCameraLogic?.IsSpectatorCamera ?? false)
            {
                //return LockToAgent ? SpectatorCameraTypes.LockToAnyAgent : SpectatorCameraTypes.Free;
                // Fix crash in tournament after watching a round and lock to an agent using "LockToAgent".
                return SpectatorCameraTypes.Free;
            }
            return otherCameraModeLogic?.GetMissionCameraLockMode(lockedToMainPlayer) ?? SpectatorCameraTypes.Invalid;
        }

        public override void OnAgentRemoved(Agent affectedAgent, Agent affectorAgent, AgentState agentState, KillingBlow blow)
        {
            base.OnAgentRemoved(affectedAgent, affectorAgent, agentState, blow);

            // Since 1.3.0 MissionScreen may be null because that OnMissionScreenFinalize may be already called.
            if (MissionScreen == null)
                return;
            if (affectedAgent == MissionScreen.LastFollowedAgent && _freeCameraLogic.IsSpectatorCamera && LockToAgent)
            {
                LeaveFromAgentOnAgentRemoved();
                //if (!Utility.IsAgentDead(Mission.MainAgent))
                //{
                //    FocusOnAgent(Mission.MainAgent);
                //}
            }
        }

        private void MissionScreenOnSpectateAgentFocusIn(Agent agent)
        {
            _showControlHintVM.SetShowText(true,
                !CommandBattleBehavior.CommandMode && (LockToAgent || Mission.MainAgent == null) && Utility.IsTeamValid(agent.Team) &&
                agent.Team == Mission.PlayerTeam, LockToAgent ? agent.Name : null);
        }

        public void DisableControlHint()
        {
            _showControlHintVM.SetShowText(false, false);
        }

        private void MissionScreenOnSpectateAgentFocusOut(Agent agent)
        {
            _showControlHintVM.SetShowText(false,
                !CommandBattleBehavior.CommandMode && Mission.MainAgent == null &&
                Mission.PlayerTeam?.ActiveAgents.Count > 0);
        }

        private void OnToggleFreeCamera(bool freeCamera)
        {
            if (!freeCamera)
            {
                LockToAgent = false;
                FocusOnFormation(null);
            }
            else if (!LockToAgent)
            {
                if (Mission.Mode != MissionMode.Deployment)
                {
                    // Move camera backward and up when switching to free camera
                    var direction = MissionScreen.CombatCamera.Direction;
                    var z = direction.z;
                    var directionZLimit = -0.75f;
                    if (z >= directionZLimit)
                    {
                        direction = (direction.AsVec2.Normalized() * MathF.Sqrt(1f - directionZLimit * directionZLimit)).ToVec3() + Vec3.Up * directionZLimit;
                    }
                    var diff = direction / direction.z * _config.RaisedHeight;
                    if (RTSCameraSkillBehavior.ShouldLimitCameraDistance(Mission))
                    {
                        var limit = MathF.Max(RTSCameraSkillBehavior.CameraDistanceLimit - 3f, 1f);
                        var scale = MathF.Min(1f, limit / MathF.Max(diff.AsVec2.Length ,1f), limit * _cameraDistanceLimitVerticalScale / MathF.Max(diff.z, 1f));
                        diff *= scale;
                    }
                    if (MissionScreen.LastFollowedAgent != null)
                    {
                        var moveOrigin = Utility.GetCameraFrameWhenLockedToAgent(MissionScreen, MissionScreen.LastFollowedAgent, SpectatorCameraTypes.LockToMainPlayer, MissionScreen.CameraElevation, MissionScreen.CameraBearing);
                        diff = moveOrigin.origin - MissionScreen.CombatCamera.Frame.origin + diff;
                    }
                    BeginForcedMove(diff);
                }
                LeaveFromAgent();
            }
        }

        private void UpdateFlyCamera(float dt)
        {
            HandleRotateInput(dt);
            double referenceFrames = dt * ReferenceCameraFps;
            MatrixFrame cameraFrame = MatrixFrame.Identity;
            cameraFrame.rotation.RotateAboutSide(1.57079637f);
            cameraFrame.rotation.RotateAboutForward(CameraBearing);
            cameraFrame.rotation.RotateAboutSide(CameraElevation);
            //if (!MissionScreen.IsPhotoModeEnabled)
            //    cameraFrame.rotation.RotateAboutSide((float?)CameraAddedElevation?.GetValue(MissionScreen) ?? 0f);
            cameraFrame.origin = CameraPosition;


            if (FocusedFormation != null)
            {
                if (FocusOnFormationMode.GetPositionToLookAt(FocusedFormation, out Vec3 positionToLookAt))
                {
                    var direction = cameraFrame.rotation.TransformToParent(-Vec3.Up).NormalizedCopy();
                    if (_currentPositionLookingAt == null)
                    {
                        _currentPositionLookingAt = cameraFrame.origin + direction * _lookingDistance;
                        _lookingDistanceToAdd = 0f;
                    }
                    _currentPositionLookingAt += (positionToLookAt - _currentPositionLookingAt) * 2f * dt;
                    var targetPosition = (Vec3)_currentPositionLookingAt - direction * _lookingDistance; // Adjust the distance as needed
                    cameraFrame.origin = targetPosition;
                }
                else
                {
                    FocusOnFormation(null);
                }
            }

            float heightFactorForHorizontalMove;
            float heightFactorForVerticalMove;
            var scene = Mission.Scene;
            bool isNaval = Mission.IsNavalBattle;
            bool isEditMode = MBEditor.IsEditModeOn;
            bool constantSpeed = _config.ConstantSpeed;
            bool ignoreTerrain = _config.IgnoreTerrain;
            bool followsTerrain = _config.CameraHeightFollowsTerrain;
            float terrainHeight = followsTerrain || (!constantSpeed && !isNaval && ignoreTerrain)
                ? scene.GetTerrainHeight(cameraFrame.origin.AsVec2)
                : 0f;
            float waterHeight = isNaval && (!constantSpeed || !isEditMode) ? scene.GetWaterLevel() : 0f;

            if (!constantSpeed)
            {
                float heightAtPosition = isNaval ? waterHeight : ignoreTerrain ? terrainHeight : scene.GetGroundHeightAtPosition(cameraFrame.origin);
                float heightFactor = (float)(1.0 + (cameraFrame.origin.z - (double)heightAtPosition - 0.5) / 2);
                heightFactorForHorizontalMove = MathF.Clamp(heightFactor, 1f, 30f);
                heightFactorForVerticalMove = MathF.Clamp(heightFactor, 1f, 20f);
            }
            else
            {
                heightFactorForHorizontalMove = 10;
                heightFactorForVerticalMove = 5;
            }

            if (RTSCameraGameKeyCategory.GetKey(GameKeyEnum.IncreaseCameraSpeed).IsKeyPressedInOrder())
                _cameraSpeedMultiplier *= 1.25f;
            if (RTSCameraGameKeyCategory.GetKey(GameKeyEnum.DecreaseCameraSpeed).IsKeyPressedInOrder())
                _cameraSpeedMultiplier *= 0.8f;
            if (RTSCameraGameKeyCategory.GetKey(GameKeyEnum.ResetCameraSpeed).IsKeyPressedInOrder())
                _cameraSpeedMultiplier = 1f;
            Vec3 speedBeforeDecay = _cameraSpeed;
            double movementRetention = _cameraSmoothMode && (speedBeforeDecay.x != 0f || speedBeforeDecay.y != 0f || speedBeforeDecay.z != 0f)
                ? Math.Pow(ReferenceMovementRetention, referenceFrames)
                : 1.0;
            _cameraSpeed *= (float)movementRetention;
            //if (MissionScreen.InputManager.IsControlDown())
            //{
            //    float num = MissionScreen.SceneLayer.Input.GetDeltaMouseScroll() * 0.008333334f;
            //    if (num > 0.00999999977648258)
            //        _cameraSpeedMultiplier *= 1.25f;
            //    else if (num < -0.00999999977648258)
            //        _cameraSpeedMultiplier *= 0.8f;
            //}
            float cameraBasicSpeed = 3f * _cameraSpeedMultiplier * MovementSpeedFactor;
            if (MissionScreen.SceneLayer.Input.IsGameKeyDown(CombatHotKeyCategory.Zoom))
                cameraBasicSpeed *= _shiftSpeedMultiplier;
            if (!_cameraSmoothMode)
            {
                _cameraSpeed.x = 0.0f;
                _cameraSpeed.y = 0.0f;
                _cameraSpeed.z = 0.0f;
            }

            Vec3 speedAfterDecay = _cameraSpeed;
            Vec2 horizontalInput = Vec2.Zero;
            float keyInputVertical = 0;
            //if (!MissionScreen.InputManager.IsControlDown() || !MissionScreen.InputManager.IsAltDown())
            {
                Vec2 keyInput = Vec2.Zero;
                Vec2 mouseInput = Vec2.Zero;
                if (RTSCameraGameKeyCategory.GetKey(GameKeyEnum.CameraMoveForward).IsKeyDown())
                    ++keyInput.y;
                if (RTSCameraGameKeyCategory.GetKey(GameKeyEnum.CameraMoveBackward).IsKeyDown())
                    --keyInput.y;
                if (RTSCameraGameKeyCategory.GetKey(GameKeyEnum.CameraMoveLeft).IsKeyDown())
                    --keyInput.x;
                if (RTSCameraGameKeyCategory.GetKey(GameKeyEnum.CameraMoveRight).IsKeyDown())
                    ++keyInput.x;
                if (RTSCameraGameKeyCategory.GetKey(GameKeyEnum.CameraMoveUp).IsKeyDown())
                    ++keyInputVertical;
                if (RTSCameraGameKeyCategory.GetKey(GameKeyEnum.CameraMoveDown).IsKeyDown())
                    --keyInputVertical;

                if (MissionScreen.MouseVisible && !MissionScreen.SceneLayer.Input.IsKeyDown(InputKey.RightMouseButton) && !RTSCameraGameKeyCategory.GetKey(GameKeyEnum.CameraMoveByMouse).IsKeyDown())
                {
                    if (Mission.Mode != MissionMode.Conversation)
                    {
                        float x = MissionScreen.SceneLayer.Input.GetMousePositionRanged().x;
                        float y = MissionScreen.SceneLayer.Input.GetMousePositionRanged().y;
                        if (x <= 0.01 && (y < 0.01 || y > 0.25))
                            --mouseInput.x;
                        else if (x >= 0.99 && (y < 0.01 || y > 0.25))
                            ++mouseInput.x;
                        if (y <= 0.01)
                            ++mouseInput.y;
                        else if (y >= 0.99)
                            --mouseInput.y;
                    }
                }

                if (mouseInput.LengthSquared > 0.0)
                    mouseInput.Normalize();

                if (!MissionScreen.MouseVisible && MissionScreen.SceneLayer.Input.GetIsControllerConnected())
                {
                    var x = MissionScreen.SceneLayer.Input.GetKeyState(InputKey.ControllerLStick).X;
                    var y = MissionScreen.SceneLayer.Input.GetKeyState(InputKey.ControllerLStick).Y;
                    if (MathF.Abs(x) < 0.2f)
                        x = 0.0f;
                    if (MathF.Abs(y) < 0.2f)
                        y = 0.0f;
                    keyInput.x += x;
                    keyInput.y += y;
                }
                if (keyInput.LengthSquared > 0.0)
                    keyInput.Normalize();

                horizontalInput = keyInput + mouseInput;
                if (horizontalInput != Vec2.Zero || keyInputVertical != 0)
                {
                    FocusOnFormation(null);
                }
                _cameraSpeed += (horizontalInput * cameraBasicSpeed * heightFactorForHorizontalMove).ToVec3(keyInputVertical * cameraBasicSpeed * heightFactorForVerticalMove);
            }
            float horizontalLimit = heightFactorForHorizontalMove * cameraBasicSpeed;
            float verticalLimit = heightFactorForVerticalMove * cameraBasicSpeed * VerticalMovementSpeedFactor;
            _cameraSpeed.x = MBMath.ClampFloat(_cameraSpeed.x, -horizontalLimit, horizontalLimit);
            _cameraSpeed.y = MBMath.ClampFloat(_cameraSpeed.y, -horizontalLimit, horizontalLimit);
            _cameraSpeed.z = MBMath.ClampFloat(_cameraSpeed.z, -verticalLimit, verticalLimit);

            Vec3 speedDisplacement = _cameraSpeed * dt;
            if (_cameraSmoothMode)
            {
                // Integrate free coasting from the velocity lost this frame, using the 120 FPS stopping distance.
                float coastingTime = (float)((1.0 - movementRetention) * ReferenceCoastingTime);
                if (horizontalInput.x == 0f && _cameraSpeed.x == speedAfterDecay.x)
                    speedDisplacement.x = speedBeforeDecay.x * coastingTime;
                if (horizontalInput.y == 0f && _cameraSpeed.y == speedAfterDecay.y)
                    speedDisplacement.y = speedBeforeDecay.y * coastingTime;
                if (keyInputVertical == 0f && _cameraSpeed.z == speedAfterDecay.z)
                    speedDisplacement.z = speedBeforeDecay.z * coastingTime;
            }

            if (followsTerrain)
            {
                bool hasVerticalInput = keyInputVertical != 0 || TaleWorlds.InputSystem.Input.DeltaMouseScroll != 0;
                if (_previousHeightToTerrain.HasValue && !hasVerticalInput)
                {
                    cameraFrame.origin.z = _previousHeightToTerrain.Value + terrainHeight;
                }
            }
            if (_forceMove)
                cameraFrame.origin += ForcedMoveTick(dt);

            if (_classicMode)
            {
                float mouseScroll = Input.GetDeltaMouseScroll();
                float controllerHeightInput = 0;
                if (MissionScreen.SceneLayer.Input.IsKeyDown(InputKey.ControllerLTrigger))
                {
                    controllerHeightInput = MissionScreen.SceneLayer.Input.GetGameKeyAxis("CameraAxisY");
                    if (MathF.Abs(controllerHeightInput) < 0.2f)
                        controllerHeightInput = 0.0f;
                    // A held axis is a rate; the mouse wheel already reports a delta.
                    controllerHeightInput *= (float)referenceFrames;
                }
                float? heightBlend = null;
                Vec3 cameraMovement = Vec3.Zero;
                if (FocusedFormation != null)
                {
                    _lookingDistanceToAdd -= (mouseScroll / 200.0f + controllerHeightInput) * cameraBasicSpeed * VerticalMovementSpeedFactor;
                    if (MathF.Abs(_lookingDistanceToAdd) > 1.0 / 1000.0)
                    {
                        float diffRatio = GetHeightBlend(referenceFrames, ref heightBlend);
                        _lookingDistance += _lookingDistanceToAdd * diffRatio;
                        _lookingDistanceToAdd *= 1f - diffRatio;
                    }
                    else
                    {
                        _lookingDistance += _lookingDistanceToAdd * MathF.Min(1f, dt);
                        _lookingDistanceToAdd = 0;
                    }
                    if (RTSCameraSkillBehavior.ShouldLimitCameraDistance(Mission))
                    {
                        var maxDistance = MathF.Min(RTSCameraSkillBehavior.CameraDistanceLimit, 50f);
                        if (_lookingDistance > maxDistance)
                        {
                            _lookingDistance -= (_lookingDistance - maxDistance) * GetHeightBlend(referenceFrames, ref heightBlend);
                        }
                    }
                    _lookingDistance = MathF.Max(_lookingDistance, 1f);
                }
                else
                {
                    bool isSpeedKeyDown = RTSCameraGameKeyCategory.GetKey(GameKeyEnum.IncreaseCameraSpeed).IsKeyDownInOrder() ||
                        RTSCameraGameKeyCategory.GetKey(GameKeyEnum.DecreaseCameraSpeed).IsKeyDownInOrder() ||
                        RTSCameraGameKeyCategory.GetKey(GameKeyEnum.ResetCameraSpeed).IsKeyDownInOrder();
                    if (!isSpeedKeyDown)
                        _cameraHeightToAdd -= (mouseScroll / 2000.0f + controllerHeightInput / 100f) * verticalLimit;
                    // hold middle button and move mouse vertically to adjust height
                    if (RTSCameraGameKeyCategory.GetKey(GameKeyEnum.CameraMoveByMouse).IsKeyDown())
                    {
                        if (_levelToEdge == false)
                        {
                            _levelToEdge = true;
                            //_showControlHintLayer.InputRestrictions.SetMouseVisibility(true);
                        }
                        //_cameraHeightToAdd += 0.5f * TaleWorlds.InputSystem.Input.MouseMoveY;
                        cameraMovement.y += TaleWorlds.InputSystem.Input.MouseMoveY * 0.1f;
                        cameraMovement.x -= TaleWorlds.InputSystem.Input.MouseMoveX * 0.1f;
                    }
                    else if (_levelToEdge)
                    {
                        _levelToEdge = false;
                        //_showControlHintLayer.InputRestrictions.SetMouseVisibility(false);
                    }
                    _cameraHeightToAdd = MathF.Clamp(_cameraHeightToAdd, -verticalLimit, verticalLimit);
                }
                cameraFrame.origin += (speedDisplacement.x + cameraMovement.x) * cameraFrame.rotation.s.AsVec2.ToVec3().NormalizedCopy();
                Vec3 vec3_1 = (speedDisplacement.y + cameraMovement.y) * cameraFrame.rotation.u.AsVec2.ToVec3().NormalizedCopy();
                cameraFrame.origin -= vec3_1;
                cameraFrame.origin.z += speedDisplacement.z;
                if (MathF.Abs(_cameraHeightToAdd) > 1.0 / 1000.0)
                {
                    float diffRatio = GetHeightBlend(referenceFrames, ref heightBlend);
                    cameraFrame.origin.z += _cameraHeightToAdd * diffRatio;
                    _cameraHeightToAdd *= 1f - diffRatio;
                }            
                else
                {
                    cameraFrame.origin.z += _cameraHeightToAdd * MathF.Min(1f, dt);
                    _cameraHeightToAdd = 0.0f;
                }
                if (_cameraHeightLimit > 0.0 && cameraFrame.origin.z > (double)_cameraHeightLimit)
                    cameraFrame.origin.z = _cameraHeightLimit;
            }
            else
            {
                cameraFrame.origin += speedDisplacement.x * cameraFrame.rotation.s;
                cameraFrame.origin -= speedDisplacement.y * cameraFrame.rotation.u;
                cameraFrame.origin += speedDisplacement.z * cameraFrame.rotation.f;
            }

            if (FocusedFormation == null && RTSCameraSkillBehavior.ShouldLimitCameraDistance(Mission))
            {
                LimitCameraDistance(ref cameraFrame, dt, cameraBasicSpeed);
            }

            if (followsTerrain)
            {
                _previousHeightToTerrain = cameraFrame.origin.z - terrainHeight;
            }

            if (!isEditMode)
            {
                if (!_config.IgnoreBoundaries && !Mission.IsPositionInsideBoundaries(cameraFrame.origin.AsVec2))
                    cameraFrame.origin.AsVec2 = Mission.GetClosestBoundaryPosition(cameraFrame.origin.AsVec2);
                if (!_config.IgnoreBoundaries && Mission.Mode == MissionMode.Deployment)
                {
                    IMissionDeploymentPlan deploymentPlan = Mission.DeploymentPlan;
                    if (deploymentPlan?.HasDeploymentBoundaries(Mission.PlayerTeam) ?? false)
                    {
                        Vec2 cameraFrameVec2 = cameraFrame.origin.AsVec2;
                        if (!deploymentPlan.IsPositionInsideDeploymentBoundaries(Mission.PlayerTeam, in cameraFrameVec2))
                        {
                            Vec2 boundaryPosition = deploymentPlan.GetClosestDeploymentBoundaryPosition(Mission.PlayerTeam,
                                    in cameraFrameVec2);
                            cameraFrame.origin.AsVec2 = boundaryPosition;
                        }
                    }
                }
                if (isNaval)
                {
                    cameraFrame.origin.z = Math.Max(cameraFrame.origin.z, waterHeight - 20f);
                    cameraFrame.origin.z = Math.Min(cameraFrame.origin.z, waterHeight + 80f);
                }
                else
                {
                    float heightAtPosition = scene.GetGroundHeightAtPosition(cameraFrame.origin + new Vec3(0.0f, 0.0f, 100f));
                    if (!MissionScreen.IsCheatGhostMode && !ignoreTerrain && heightAtPosition < 9999.0)
                        cameraFrame.origin.z = Math.Max(cameraFrame.origin.z, heightAtPosition + 0.5f);
                    cameraFrame.origin.z = Math.Min(cameraFrame.origin.z, heightAtPosition + 80f);
                }
                if (cameraFrame.origin.z < -100.0)
                    cameraFrame.origin.z = -100f;
            }

            UpdateCameraFrameAndDof(cameraFrame);
        }

        private Vec3 GetCameraLimitCalculationEndpoint()
        {
            if (Mission.MainAgent == null)
                return Vec3.Invalid;
            return Utility.GetCameraTargetPositionWhenLockedToAgent(MissionScreen, Mission.MainAgent) + Vec3.Up;
        }

        private void LimitCameraDistance(ref MatrixFrame cameraFrame, float dt, float speed)
        {
            if (RTSCameraGameKeyCategory.GetKey(GameKeyEnum.IncreaseCameraDistanceLimit).IsKeyDownInOrder())
            {
                RTSCameraSkillBehavior.UpdateCameraDistanceLimit(RTSCameraSkillBehavior.CameraDistanceLimit + dt * speed);
            }
            if (RTSCameraGameKeyCategory.GetKey(GameKeyEnum.DecreaseCameraDistanceLimit).IsKeyDownInOrder())
            {
                RTSCameraSkillBehavior.UpdateCameraDistanceLimit(RTSCameraSkillBehavior.CameraDistanceLimit - dt * speed);
            }
            var mainAgentPosition = GetCameraLimitCalculationEndpoint();
            if (!mainAgentPosition.IsValid)
                return;
            var distanceLimit = RTSCameraSkillBehavior.CameraDistanceLimit;
            var heightDiff = cameraFrame.origin.z - mainAgentPosition.z;
            Vec3 targetPosition = cameraFrame.origin;
            if (heightDiff >= distanceLimit * _cameraDistanceLimitVerticalScale)
            {
                targetPosition.z = distanceLimit * _cameraDistanceLimitVerticalScale + mainAgentPosition.z;
            }
            var centerPosition = mainAgentPosition.AsVec2.ToVec3(targetPosition.z);
            var distance = targetPosition.Distance(centerPosition);
            if (distance > distanceLimit)
            {
                targetPosition = Vec3.Lerp(centerPosition, targetPosition,
                    distanceLimit / MathF.Max(distance, 1f));
            }

            cameraFrame.origin = Vec3.Lerp(targetPosition, cameraFrame.origin, MathF.Pow(0.02f, dt));
        }

        private void UpdateCameraFrameAndDof(MatrixFrame matrixFrame)
        {
            CameraPosition = matrixFrame.origin;
            CombatCamera.Frame = matrixFrame;
            UpdateDof();
            UpdateViewAngle();
            Mission.SetCameraFrame(ref matrixFrame, Zoom);
            SetCameraBearing?.Invoke(MissionScreen, CameraBearing);
            SetCameraElevation?.Invoke(MissionScreen, CameraElevation);
        }

        private static Action<MissionScreen, float> CreateCameraAngleSetter(string propertyName)
        {
            var setter = typeof(MissionScreen).GetProperty(propertyName)?.GetSetMethod(true);
            if (setter == null)
                return null;

            try
            {
                var typedSetter = (Action<MissionScreen, float>)Delegate.CreateDelegate(typeof(Action<MissionScreen, float>), setter, false);
                if (typedSetter != null)
                    return typedSetter;
            }
            catch (MethodAccessException)
            {
                // A runtime can deny delegate binding to a non-public setter.
            }

            return (screen, value) => setter.Invoke(screen, new object[] { value });
        }

        private void UpdateDof()
        {
            if (DepthOfFieldEnd < 0.0001f)
            {
                Mission.Scene.SetDepthOfFieldParameters(0, 0, false);
                Mission.Scene.SetDepthOfFieldFocus(0);
            }
            else
            {
                Mission.Scene.SetDepthOfFieldParameters(DepthOfFieldStart, DepthOfFieldEnd, false);
                if (Math.Abs(DepthOfFieldDistance) < 0.0001f)
                {
                    Mission.Scene.RayCastForClosestEntityOrTerrain(CombatCamera.Position, CombatCamera.Position + CombatCamera.Direction * 3000f, out var terrainCollisionDistance, out WeakGameEntity _, 0.5f, BodyFlags.CameraCollisionRayCastExludeFlags | BodyFlags.DontCollideWithCamera);
                    Mission.RayCastForClosestAgent(CameraPosition,
                        CombatCamera.Position + CombatCamera.Direction * 3000f, -1, 0.1f, out var agentCollisionDistance);
                    if (float.IsNaN(terrainCollisionDistance))
                    {
                        terrainCollisionDistance = float.MaxValue;
                    }

                    if (float.IsNaN(agentCollisionDistance))
                    {
                        agentCollisionDistance = float.MaxValue;
                    }
                    Mission.Scene.SetDepthOfFieldFocus(Math.Min(terrainCollisionDistance, agentCollisionDistance));
                }
                else
                {
                    Mission.Scene.SetDepthOfFieldFocus(DepthOfFieldDistance);
                }
            }
        }

        private void UpdateViewAngle()
        {
            float newDNear = !Mission.CameraIsFirstPerson ? 0.1f : 0.065f;
            CombatCamera.SetFovVertical((float)(ViewAngle * (Math.PI / 180.0)), Screen.AspectRatio, newDNear, 12500f);
            MissionScreen.SceneView?.SetCamera(CombatCamera);
        }

        private void BeginForcedMove(Vec3 vec)
        {
            _forceMove = true;
            _forceMoveInvertedProgress = 1;
            _forceMoveVec = vec;
        }

        private Vec3 ForcedMoveTick(float dt)
        {
            var previousProgress = _forceMoveInvertedProgress;
            _forceMoveInvertedProgress *= (float)Math.Pow(0.00001, dt);
            if (Math.Abs(_forceMoveInvertedProgress) < 0.00001f)
            {
                _forceMove = false;
                _forceMoveInvertedProgress = 1;
                _forceMoveVec = Vec3.Zero;
            }
            return _forceMoveVec * (previousProgress - _forceMoveInvertedProgress);
        }

        private void HandleRotateInput(float dt)
        {
            if (dt <= 0f)
                return;

            float mouseSensitivity = MissionScreen.SceneLayer.Input.GetMouseSensitivity();
            float inputXRaw = 0.0f;
            float inputYRaw = 0.0f;
            if (!MBCommon.IsPaused && Mission.Mode != MissionMode.Barter)
            {
                if (MissionScreen.MouseVisible)
                {
                    float x = MissionScreen.SceneLayer.Input.GetMousePositionRanged().x;
                    float y = MissionScreen.SceneLayer.Input.GetMousePositionRanged().y;
                    if (x <= 0.01 && y >= 0.01 && y <= 0.25)
                        inputXRaw = -1000f * dt;
                    else if (x >= 0.99 && y >= 0.01 && y <= 0.25)
                        inputXRaw = 1000f * dt;
                }
                if (!MissionScreen.SceneLayer.Input.GetIsMouseActive())
                {
                    double num3 = dt / 0.000600000028498471;
                    inputXRaw += (float)num3 * MissionScreen.SceneLayer.Input.GetGameKeyAxis("CameraAxisX");
                    if (!MissionScreen.SceneLayer.Input.IsKeyDown(InputKey.ControllerLTrigger))
                    {
                        inputYRaw += (float)-num3 * MissionScreen.SceneLayer.Input.GetGameKeyAxis("CameraAxisY");
                    }
                }
                else if (!MissionScreen.MouseVisible && !RTSCameraGameKeyCategory.GetKey(GameKeyEnum.CameraMoveByMouse).IsKeyDown())
                {
                    inputXRaw = MissionScreen.SceneLayer.Input.GetMouseMoveX();
                    inputYRaw = MissionScreen.SceneLayer.Input.GetMouseMoveY();
                }
            }
            bool smooth = SmoothRotationMode;
            float sensitivityFactor = smooth ? 5.4E-05f * 0.10f : 5.4E-05f;
            bool isSessionActive = GameNetwork.IsSessionActive;
            float inputScale = sensitivityFactor * mouseSensitivity * MissionScreen.CameraViewAngle;
            float inputX = -inputXRaw * inputScale;
            float inputY = (NativeConfig.InvertMouse ? inputYRaw : -inputYRaw) * inputScale;
            float maxDelta = isSessionActive ? 0.3f + 10f * dt : float.PositiveInfinity;
            if (isSessionActive)
            {
                inputX = MBMath.ClampFloat(inputX, -maxDelta, maxDelta);
                inputY = MBMath.ClampFloat(inputY, -maxDelta, maxDelta);
            }

            if (smooth)
            {
                if (inputX != 0f || inputY != 0f || _cameraBearingDelta != 0f || _cameraElevationDelta != 0f)
                {
                    double fade = Math.Pow(RotationRetentionPerSecond, dt);
                    double release = 1.0 - fade;
                    double inputWeight = release / (ReferenceRotationRelease * dt * ReferenceCameraFps);
                    if (isSessionActive)
                    {
                        CameraBearing += ApplyLimitedSmoothedRotation(ref _cameraBearingDelta, inputX, fade, inputWeight, maxDelta);
                        CameraElevation += ApplyLimitedSmoothedRotation(ref _cameraElevationDelta, inputY, fade, inputWeight, maxDelta);
                    }
                    else
                    {
                        // Without clamping, the released rotation is linear in the pending delta and new input.
                        double pendingToAngle = release * PendingRotationScale;
                        double inputToAngle = TotalRotationPerInput - inputWeight * PendingRotationScale;
                        CameraBearing += ApplySmoothedRotation(ref _cameraBearingDelta, inputX, fade, inputWeight, pendingToAngle, inputToAngle);
                        CameraElevation += ApplySmoothedRotation(ref _cameraElevationDelta, inputY, fade, inputWeight, pendingToAngle, inputToAngle);
                    }
                }
            }
            else
            {
                _cameraBearingDelta = inputX;
                _cameraElevationDelta = inputY;
                CameraBearing += inputX;
                CameraElevation += inputY;
            }
            CameraElevation = MBMath.ClampFloat(CameraElevation, -1.36591f, 1.121997f);
        }

        private static float GetHeightBlend(double referenceFrames, ref float? blend)
        {
            if (!blend.HasValue)
                blend = (float)(1.0 - Math.Pow(1.0 - 5.0 / ReferenceCameraFps, referenceFrames));
            return blend.Value;
        }

        private static float ApplySmoothedRotation(ref float delta, float input, double fade, double inputWeight, double pendingToAngle, double inputToAngle)
        {
            double previousDelta = delta;
            delta = (float)(previousDelta * fade + input * inputWeight);
            return (float)(previousDelta * pendingToAngle + input * inputToAngle);
        }

        private static float ApplyLimitedSmoothedRotation(ref float delta, float input, double fade, double inputWeight, float maxDelta)
        {
            double previousDelta = Math.Max(-maxDelta, Math.Min(maxDelta, delta));
            double decayedDelta = previousDelta * fade;
            double nextDelta = Math.Max(-maxDelta, Math.Min(maxDelta, decayedDelta + input * inputWeight));
            delta = (float)nextDelta;

            // Apply the accepted input minus the change in rotation still pending after this frame.
            // At 120 FPS this reduces to adding the new delta, as before.
            double acceptedInput = (nextDelta - decayedDelta) / inputWeight;
            double rotation = acceptedInput / ReferenceRotationRelease + (previousDelta - nextDelta) * PendingRotationScale;
            return (float)Math.Max(-maxDelta, Math.Min(maxDelta, rotation));
        }

        public override void OnPreDisplayMissionTick(float dt)
        {
            base.OnPreDisplayMissionTick(dt);

            //if (!_isOrderViewOpen &&
            //    (Input.IsGameKeyReleased(8) ||
            //     (Input.IsGameKeyReleased(9) && !_rightButtonDraggingMode)))
            //{
            //    LockToAgent = true;
            //}

            if (LockToAgent && (Math.Abs(Input.GetDeltaMouseScroll()) > 0.0001f ||
                                RTSCameraGameKeyCategory.GetKey(GameKeyEnum.CameraMoveForward).IsKeyDown() ||
                                RTSCameraGameKeyCategory.GetKey(GameKeyEnum.CameraMoveBackward).IsKeyDown() ||
                                RTSCameraGameKeyCategory.GetKey(GameKeyEnum.CameraMoveLeft).IsKeyDown() ||
                                RTSCameraGameKeyCategory.GetKey(GameKeyEnum.CameraMoveRight).IsKeyDown() ||
                                RTSCameraGameKeyCategory.GetKey(GameKeyEnum.CameraMoveUp).IsKeyDown() ||
                                RTSCameraGameKeyCategory.GetKey(GameKeyEnum.CameraMoveDown).IsKeyDown() ||
                                Input.GetIsControllerConnected() &&
                                (Input.GetKeyState(InputKey.ControllerLStick).y != 0.0 ||
                                 Input.GetKeyState(InputKey.ControllerLStick).x != 0.0)))
            {
                LeaveFromAgent();
            }
            ElevatedCameraSubView.OnPreDisplayMissionTick();
        }


        public bool RequestCameraGoTo(Vec3 position, Vec3 direction = new Vec3())
        {
            if (!_freeCameraLogic.IsSpectatorCamera)
            {
                _freeCameraLogic.SwitchCamera();
                _forceMove = false;
            }
            else if (LockToAgent)
            {
                LeaveFromAgent();
            }

            //Utility.SmoothMoveToPositionAndDirection(MissionScreen, position,
            //    MathF.Asin(Vec3.DotProduct(direction, Vec3.Up)), direction.AsVec2.AngleBetween(Vec2.Forward),
            //    direction.Length > 0.5, direction.Length > 0.5);
            BeginForcedMove(position - MissionScreen.CombatCamera.Position);

            return true;
        }

        public bool RequestCameraGoTo(Vec2 position, Vec2 direction = new Vec2())
        {
            if (!_freeCameraLogic.IsSpectatorCamera)
            {
                _freeCameraLogic.SwitchCamera();
                _forceMove = false;
            }
            else if (LockToAgent)
            {
                LeaveFromAgent();
            }

            //Utility.SmoothMoveToPositionAndDirection(MissionScreen,
            //    position.ToVec3(MissionScreen.CombatCamera.Position.Z), 0, direction.AngleBetween(Vec2.Forward), false,
            //    direction.Length > 0.5);

            BeginForcedMove(position.ToVec3(MissionScreen.CombatCamera.Position.Z) - MissionScreen.CombatCamera.Position);
            return true;
        }
    }
}
