using HarmonyLib;
using MissionSharedLibrary.Utilities;
using RTSCamera.Config;
using RTSCamera.Logic;
using RTSCamera.Patch.Fix;
using System.Reflection;
using TaleWorlds.Core;
using TaleWorlds.InputSystem;
using TaleWorlds.Localization;
using TaleWorlds.MountAndBlade;
using TaleWorlds.MountAndBlade.ViewModelCollection.Order;
using TaleWorlds.MountAndBlade.ViewModelCollection.Order.Visual;

namespace RTSCamera.Patch.Naval
{
    public class NavalToggleShipOrderOrder : VisualOrder
    {
        private readonly TextObject _positiveOrderName;
        private readonly TextObject _negativeOrderName;
        private readonly string _iconId;

        public NavalToggleShipOrderOrder(
          string stringId,
          string iconId,
          TextObject positiveOrder,
          TextObject negativeOrder)
          : base(stringId)
        {
            this._positiveOrderName = positiveOrder;
            this._negativeOrderName = negativeOrder;
            _iconId = iconId;
        }

        public override TextObject GetName(OrderController orderController)
        {
            switch (GetActiveState(orderController))
            {
                case OrderState.PartiallyActive:
                case OrderState.Active:
                    return this._positiveOrderName;
                default:
                    return this._negativeOrderName;
            }
        }
        public override bool IsTargeted() => false;

        protected override bool? OnGetFormationHasOrder(Formation formation)
        {
            if (Agent.Main == null)
                return null;
            if (Agent.Main.Formation == formation)
            {
                return Patch_MissionShip.ShouldAIControlPlayerShipInPlayerMode && !Utilities.Utility.IsPlayerPilotingSelectedShip();
            }
            return null;
        }

        private static MethodInfo _afterSetOrder = AccessTools.Method("TaleWorlds.MountAndBlade.OrderController:AfterSetOrder");
        private MissionOrderVM _orderMenuToRestore;

        public override void ExecuteOrder(
          OrderController orderController,
          VisualOrderExecutionParameters executionParameters)
        {
            var menu = Utility.GetMissionOrderVM(Mission.Current);
            _orderMenuToRestore = CanRefreshShipOrders() && !Patch_MissionOrderVM.ShouldKeepOpen() &&
                menu?.IsToggleOrderShown == true && Patch_MissionOrderVM.HasCommandAuthority(menu) ? menu : null;
            if (GetActiveState(orderController) == OrderState.Active)
            {
                Patch_MissionShip.ShouldAIControlPlayerShipInPlayerMode = false;
                _afterSetOrder.Invoke(orderController, new object[] { OrderType.AIControlOff });
                Utility.DisplayLocalizedText("str_rts_camera_soldiers_stop_controlling_ship");
                orderController.SetOrder(OrderType.StandYourGround);
                Utilities.Utility.CancelAIPilotPlayerShip(Mission.Current);
            }
            else
            {
                Patch_MissionShip.ShouldAIControlPlayerShipInPlayerMode = true;
                Patch_MissionShip.AIPilotShipCommandJustGiven = true;
                _afterSetOrder.Invoke(orderController, new object[] { OrderType.AIControlOn });
                Utility.DisplayLocalizedText("str_rts_camera_soldiers_start_controlling_ship");
                if (RTSCameraConfig.Get().SteeringModeWhenPlayerStopsPiloting == SteeringMode.DelegateCommand)
                {
                    orderController.SetOrder(OrderType.AIControlOn);
                }
            }
        }

        public void OnOrderExecuted(MissionOrderVM executedMenu)
        {
            var menu = _orderMenuToRestore;
            _orderMenuToRestore = null;
            if (menu == null || menu != executedMenu)
                return;
            if (menu.IsToggleOrderShown)
                Patch_MissionOrderVM.TryRefreshVisibleOrders(menu);
            else
                Patch_MissionOrderVM.TryOpenAfterRefresh(Mission.Current, menu);
        }

        public static bool CanRefreshShipOrders()
        {
            return !Input.IsGamepadActive && Mission.Current?.IsNavalBattle == true &&
                !(RTSCameraLogic.Instance?.SwitchFreeCameraLogic.IsSpectatorCamera ?? false);
        }

        public static void RefreshOrdersIfShipControlChanged(MissionOrderVM vm)
        {
            if (!CanRefreshShipOrders() || vm?.IsToggleOrderShown != true ||
                Mission.Current.MissionEnded || Mission.Current.Mode == MissionMode.Deployment || vm.TroopController.IsTransferActive ||
                !Patch_MissionOrderVM.HasCommandAuthority(vm) || Patch_MissionOrderVM.HasBeenClosedInThisTick)
                return;

            bool hasToggle = false, hasShipOrders = false, hasTroopOrders = false;
            foreach (var set in vm.OrderSets)
            {
                hasToggle |= set.OrderSet.StringId == "order_soldier_pilot_ship";
                hasShipOrders |= set.OrderSet.StringId == "order_movement_skirmish";
                hasTroopOrders |= set.OrderSet.StringId == "naval_troop_defend_ship_order";
            }
            if (!hasToggle || hasShipOrders == hasTroopOrders ||
                hasShipOrders == Patch_NavalDLCHelpers.IsShipOrderAvailable())
                return;

            Patch_MissionOrderVM.TryRefreshVisibleOrders(vm);
        }

        protected override string GetIconId()
        {
            return this._lastActiveState == OrderState.Active ? _iconId + "_active" : _iconId;
        }
    }
}
