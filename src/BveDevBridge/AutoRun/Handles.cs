using System;
using BveTypes;
using BveTypes.ClassWrappers;
using FastMember;
using TypeWrapping;

namespace BveDevBridge.AutoRun
{
    /// <summary>
    /// Moves the driver's handles the way a controller does: through BVE's own input events, so that sounds, panel and plugin
    /// see an ordinary operation. The handles are read back; if BVE did not follow, the values are set directly instead.
    /// </summary>
    internal sealed class Handles
    {
        private const int ReverserAxis = 0, PowerAxis = 1, BrakeAxis = 2, OneLeverAxis = 3, AtsKeys = -2;
        private readonly InputManager input;
        private readonly HandleSet handles;
        private readonly bool oneLever;
        private readonly FastEvent leverMoved, keyDown, keyUp;
        private int power, brake;
        private bool confirmPressed;

        public bool Direct { get; private set; }
        public int Moves { get; private set; }

        public Handles(BveTypeSet types, InputManager input, CabBase cab)
        {
            this.input = input;
            handles = cab.Handles;
            oneLever = types.GetClassInfoOf<OneLeverCab>().OriginalType.IsInstanceOfType(cab.Src);
            ClassMemberSet members = types.GetClassInfoOf<InputManager>();
            leverMoved = members.GetSourceEventOf("LeverMoved");
            keyDown = members.GetSourceEventOf("KeyDown");
            keyUp = members.GetSourceEventOf("KeyUp");
            Accept();
        }

        public int Power => handles.PowerNotch;
        public int Brake => handles.BrakeNotch;

        /// <summary>Somebody else has moved a handle since the last command.</summary>
        public bool TouchedByOthers => handles.PowerNotch != power || handles.BrakeNotch != brake;

        public void Accept()
        {
            power = handles.PowerNotch;
            brake = handles.BrakeNotch;
        }

        public bool PutForward()
        {
            if (handles.ReverserPosition == ReverserPosition.F) return true;
            Raise(leverMoved, ReverserAxis, 1);
            if (handles.ReverserPosition != ReverserPosition.F) handles.ReverserPosition = ReverserPosition.F;
            return handles.ReverserPosition == ReverserPosition.F;
        }

        /// <summary>False when the handles do not follow at all.</summary>
        public bool Move(int toPower, int toBrake)
        {
            if (toPower == handles.PowerNotch && toBrake == handles.BrakeNotch) { Accept(); return true; }
            Moves++;
            if (!Direct)
            {
                if (oneLever) Raise(leverMoved, OneLeverAxis, toBrake > 0 ? -toBrake : toPower);
                else
                {
                    if (toBrake != handles.BrakeNotch) Raise(leverMoved, BrakeAxis, toBrake);
                    if (toPower != handles.PowerNotch) Raise(leverMoved, PowerAxis, toPower);
                }
            }
            if (toPower != handles.PowerNotch || toBrake != handles.BrakeNotch)
            {
                Direct = true;
                if (toPower != handles.PowerNotch) handles.PowerNotch = toPower;
                if (toBrake != handles.BrakeNotch) handles.BrakeNotch = toBrake;
            }
            Accept();
            return toPower == power && toBrake == brake;
        }

        /// <summary>The ATC confirmation key (S) is held for one step; plugins that poll it see it that way.</summary>
        public void Confirm(bool press)
        {
            if (press == confirmPressed) return;
            confirmPressed = press;
            Raise(press ? keyDown : keyUp, AtsKeys, 0);
        }

        /// <summary>
        /// BveTypes' own Invoke reaches only the last of several subscribers; the cab and the plugin both listen. The type of the
        /// arguments, InputEventArgs(axis, value), is taken from the event, so that BVE's own DLL is not needed for building.
        /// </summary>
        private void Raise(FastEvent target, int axis, int value)
        {
            if (!(target.DelegateField.GetValue(input.Src) is Delegate subscribers)) return;
            Type arguments = subscribers.GetType().GetMethod("Invoke").GetParameters()[1].ParameterType;
            subscribers.DynamicInvoke(input.Src, Activator.CreateInstance(arguments, axis, value));
        }
    }
}
