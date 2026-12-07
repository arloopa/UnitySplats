// Copyright (c) 2026 ARLOOPA
// SPDX-License-Identifier: MIT

#ifndef GSPLAT_DISPATCH_INCLUDED
#define GSPLAT_DISPATCH_INCLUDED

// Graphics APIs accept at most 65,535 thread groups per dispatch dimension, which caps a 1D
// launch of 256-thread groups at 16,776,960 threads. GsplatUtils.Dispatch1D splits larger
// launches into a 2D grid of groups and sets this to the width of one grid row in threads.
uint _GsplatDispatchRowThreads;

// Linear thread index of a 1D launch dispatched through GsplatUtils.Dispatch1D.
uint GsplatDispatchIndex(uint3 dispatchThreadId)
{
    return dispatchThreadId.y * _GsplatDispatchRowThreads + dispatchThreadId.x;
}

#endif
