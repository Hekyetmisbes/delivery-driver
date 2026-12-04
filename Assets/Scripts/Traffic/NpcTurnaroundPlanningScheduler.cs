using System;
using System.Collections.Generic;
using UnityEngine;

namespace TrafficSystem
{
    /// <summary>
    /// Opt-in main-thread scheduler for guarded turnaround geometry only.
    /// One shared slice per Unity Update frame, round-robin across requests.
    /// No runtime auto-installation, drive ownership or maneuver approval.
    /// </summary>
    public sealed class NpcTurnaroundPlanningScheduler : MonoBehaviour
    {
        public const int WorkBudget=32;
        public const double SoftMilliseconds=2.0;
        public const int Capacity=16;
        private static NpcTurnaroundPlanningScheduler owner;
        private readonly List<Ticket> pending=new List<Ticket>();
        private readonly List<Ticket> owned=new List<Ticket>();
        public int LastProcessedFrame { get; private set; }=-1;
        public int LastFrameUnits { get; private set; }
        public double LastFrameMilliseconds { get; private set; }
        public int ProcessedFrames { get; private set; }
        public int MaxFrameUnits { get; private set; }
        public double MaxFrameMilliseconds { get; private set; }
        public double CumulativeFrameMilliseconds { get; private set; }
        public int OverSoftFrames { get; private set; }
        public int PendingCount=>pending.Count;

        public sealed class Ticket
        {
            internal NpcCarAgent Agent;
            internal NpcTurnaroundPlanningSession Session;
            public bool Finished { get; internal set; }
            public bool Cancelled { get; internal set; }
            public int Slices { get; internal set; }
            public int LastSliceFrame { get; internal set; }=-1;
            public long WorkUnits=>Session.WorkUnits;

            // Optional final snapshot check, separate from the Update budget.
            // Caller must release the ticket even on failure.
            public bool TryRevalidateSelected(out int samplesChecked,out int rejection)
            {
                samplesChecked=0;rejection=0;
                if(Cancelled||!Finished)return false;
                try
                {
                    bool clear=Session.TryRevalidateSelected(out samplesChecked,out rejection);
                    if(Session.IsInvalidated)Cancelled=true;
                    return clear;
                }
                catch
                {
                    if(Session.IsInvalidated)Cancelled=true;
                    throw;
                }
            }

            public bool TryGetResult(out NpcTurnaroundGeometry.SearchResult result)
            {
                result=null;
                if(Cancelled||!Finished)return false;
                if(Session.TryGetResult(out result))return true;
                if(Session.IsInvalidated)Cancelled=true;
                return false;
            }
        }

        private void OnEnable()
        {
            if(owner!=null&&owner!=this)
            {
                Debug.LogError("Only one active NPC turnaround planning scheduler is supported.");
                enabled=false;
                return;
            }
            owner=this;
        }

        // Request creation is explicit. Caller owns provisioning the correct
        // surface source; completed tickets must be released using Cancel.
        public Ticket Enqueue(NpcCarAgent agent,NpcTurnaroundSurfaceSource source,
            BoxCollider body,WheelCollider[] wheels) => Enqueue(agent,source,body,wheels,false);

        // Same queue and shared budget, explicitly bound to a granted
        // terminal reservation. Ticket cancellation never releases ownership.
        public Ticket EnqueueReserved(NpcCarAgent agent,NpcTurnaroundSurfaceSource source,
            BoxCollider body,WheelCollider[] wheels) => Enqueue(agent,source,body,wheels,true);

        private Ticket Enqueue(NpcCarAgent agent,NpcTurnaroundSurfaceSource source,
            BoxCollider body,WheelCollider[] wheels,bool reserved)
        {
            if(!Application.isPlaying||!isActiveAndEnabled||owner!=this)
                throw new InvalidOperationException("An active Play Mode planning scheduler is required.");
            if(owned.Count>=Capacity||owned.Exists(t=>t.Agent==agent))
                throw new InvalidOperationException("Planning queue full or duplicate vehicle request.");
            var session=reserved?NpcTurnaroundPlanningSession.BeginReserved(agent,source,body,wheels):
                NpcTurnaroundPlanningSession.Begin(agent,source,body,wheels);
            var ticket=new Ticket{Agent=agent,Session=session};
            owned.Add(ticket);pending.Add(ticket);
            return ticket;
        }

        public void Cancel(Ticket ticket)
        {
            if(ticket==null||!owned.Remove(ticket))return;
            pending.Remove(ticket);
            ticket.Session.Dispose();
            ticket.Cancelled=true;
        }

        private void Update()
        {
            if(owner!=this||pending.Count==0||LastProcessedFrame==Time.frameCount)return;
            LastProcessedFrame=Time.frameCount;
            ProcessedFrames++;
            LastFrameUnits=0;
            var clock=System.Diagnostics.Stopwatch.StartNew();
            var ticket=pending[0];pending.RemoveAt(0);
            try
            {
                LastFrameUnits=ticket.Session.Advance(WorkBudget,SoftMilliseconds);
                ticket.Slices++;
                ticket.LastSliceFrame=LastProcessedFrame;
                if(ticket.Session.IsInvalidated)
                {
                    Cancel(ticket);
                    return;
                }
                if(ticket.Session.TryGetResult(out _))
                    ticket.Finished=true;
                else if(ticket.Session.IsInvalidated)
                    Cancel(ticket);
                else
                    pending.Add(ticket);
            }
            catch(Exception ex)
            {
                Cancel(ticket);
                Debug.LogException(ex);
            }
            finally
            {
                LastFrameMilliseconds=clock.Elapsed.TotalMilliseconds;
                MaxFrameUnits=Math.Max(MaxFrameUnits,LastFrameUnits);
                MaxFrameMilliseconds=Math.Max(MaxFrameMilliseconds,LastFrameMilliseconds);
                CumulativeFrameMilliseconds+=LastFrameMilliseconds;
                if(LastFrameMilliseconds>SoftMilliseconds)OverSoftFrames++;
            }
        }

        private void OnDisable()
        {
            foreach(var ticket in owned)
            {
                ticket.Session.Dispose();
                ticket.Cancelled=true;
            }
            pending.Clear();owned.Clear();
            if(owner==this)owner=null;
        }
    }
}
