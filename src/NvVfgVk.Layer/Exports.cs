using System.Runtime.InteropServices;
using NvVfgVk.Core.Diagnostics;
using NvVfgVk.Core.Time;
using NvVfgVk.Vulkan.Dispatch;
using NvVfgVk.Vulkan.Interop;
using Vortice.Vulkan;

namespace NvVfgVk.Layer;

/// <summary>
/// The layer as the Vulkan loader sees it: the three exported functions and the functions this layer puts in front of
/// the chain's own. Every one of them is called from native code, so none lets an exception out: what can
/// still be passed on is passed on, and what cannot fails the one call with a Vulkan error.
/// </summary>
internal static unsafe class Exports
{
    /// <summary>The loader calls this first, and takes the two <c>GetProcAddr</c>s from what it fills in.</summary>
    [UnmanagedCallersOnly(EntryPoint = "vkNegotiateLoaderLayerInterfaceVersion")]
    public static VkResult Negotiate(NegotiateLayerInterface* version)
    {
        // Interface 2 is the one with this function in it; a loader that offers less cannot use this layer.
        if (version == null
            || version->SType != NegotiateLayerStructType.InterfaceStruct
            || version->LoaderLayerInterfaceVersion < LayerInterface.CurrentInterfaceVersion)
        {
            return VkResult.ErrorInitializationFailed;
        }

        version->LoaderLayerInterfaceVersion = LayerInterface.CurrentInterfaceVersion;
        version->GetInstanceProcAddr = &GetInstanceProcAddr;
        version->GetDeviceProcAddr = &GetDeviceProcAddr;
        version->GetPhysicalDeviceProcAddr = null;
        return VkResult.Success;
    }

    [UnmanagedCallersOnly(EntryPoint = "vkGetInstanceProcAddr")]
    public static nint GetInstanceProcAddr(nint instance, byte* name)
    {
        try
        {
            if (name == null)
            {
                return 0;
            }

            var wanted = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(name);

            // Functions that need no instance.
            if (wanted.SequenceEqual("vkGetInstanceProcAddr"u8))
            {
                return (nint)(delegate* unmanaged<nint, byte*, nint>)&GetInstanceProcAddr;
            }

            if (wanted.SequenceEqual("vkCreateInstance"u8))
            {
                return (nint)(delegate* unmanaged<VkInstanceCreateInfo*, VkAllocationCallbacks*, VkInstance*, VkResult>)&CreateInstance;
            }

            if (wanted.SequenceEqual("vkEnumerateInstanceLayerProperties"u8))
            {
                return (nint)(delegate* unmanaged<uint*, VkLayerProperties*, VkResult>)&EnumerateInstanceLayerProperties;
            }

            if (wanted.SequenceEqual("vkEnumerateInstanceExtensionProperties"u8))
            {
                return (nint)(delegate* unmanaged<byte*, uint*, VkExtensionProperties*, VkResult>)&EnumerateInstanceExtensionProperties;
            }

            if (instance == 0)
            {
                // vkCreateDevice is answered without an instance, as the loader's own end of the chain answers it:
                // layers above this one (vkBasalt, RTSS, anything built on the sample layer) fetch the next link's
                // vkCreateDevice that way and call the result unchecked.
                return wanted.SequenceEqual("vkCreateDevice"u8)
                    ? (nint)(delegate* unmanaged<VkPhysicalDevice, VkDeviceCreateInfo*, VkAllocationCallbacks*, VkDevice*, VkResult>)&CreateDevice
                    : 0;
            }

            var mine = InstanceFunction(wanted);
            if (mine == 0)
            {
                mine = DeviceFunction(wanted);
            }

            var state = LayerState.Instances.Find(DispatchKey.Of(instance));
            if (state is null)
            {
                // An instance this layer never saw created: there is no chain to ask, and nothing of ours to offer.
                return 0;
            }

            // A function is only offered when the chain below has it: asking for one whose extension is not enabled
            // must return null whether or not this layer would take it.
            var below = state.Next.Get(name);
            return below == 0 || mine == 0 ? below : mine;
        }
#pragma warning disable CA1031 // See the class remarks: nothing is thrown into native code.
        catch (Exception)
#pragma warning restore CA1031
        {
            return 0;
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "vkGetDeviceProcAddr")]
    public static nint GetDeviceProcAddr(nint device, byte* name)
    {
        try
        {
            if (name == null || device == 0)
            {
                return 0;
            }

            var state = LayerState.Devices.Find(DispatchKey.Of(device));
            if (state is null)
            {
                return 0;
            }

            var wanted = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(name);
            var below = state.Next.Get(name);
            var mine = DeviceFunction(wanted);
            return below == 0 || mine == 0 ? below : mine;
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
            return 0;
        }
    }

    /// <summary>The instance-level functions this layer takes, by name. 0 for any other.</summary>
    internal static nint InstanceFunction(ReadOnlySpan<byte> name)
    {
        if (name.SequenceEqual("vkDestroyInstance"u8))
        {
            return (nint)(delegate* unmanaged<VkInstance, VkAllocationCallbacks*, void>)&DestroyInstance;
        }

        if (name.SequenceEqual("vkCreateDevice"u8))
        {
            return (nint)(delegate* unmanaged<VkPhysicalDevice, VkDeviceCreateInfo*, VkAllocationCallbacks*, VkDevice*, VkResult>)&CreateDevice;
        }

        if (name.SequenceEqual("vkEnumerateDeviceLayerProperties"u8))
        {
            return (nint)(delegate* unmanaged<VkPhysicalDevice, uint*, VkLayerProperties*, VkResult>)&EnumerateDeviceLayerProperties;
        }

        if (name.SequenceEqual("vkEnumerateDeviceExtensionProperties"u8))
        {
            return (nint)(delegate* unmanaged<VkPhysicalDevice, byte*, uint*, VkExtensionProperties*, VkResult>)&EnumerateDeviceExtensionProperties;
        }

        if (name.SequenceEqual("vkCreateWaylandSurfaceKHR"u8))
        {
            return (nint)(delegate* unmanaged<VkInstance, VkWaylandSurfaceCreateInfoKHR*, VkAllocationCallbacks*, VkSurfaceKHR*, VkResult>)&SurfaceHooks.CreateWaylandSurface;
        }

        if (name.SequenceEqual("vkCreateXcbSurfaceKHR"u8))
        {
            return (nint)(delegate* unmanaged<VkInstance, VkXcbSurfaceCreateInfoKHR*, VkAllocationCallbacks*, VkSurfaceKHR*, VkResult>)&SurfaceHooks.CreateXcbSurface;
        }

        if (name.SequenceEqual("vkCreateXlibSurfaceKHR"u8))
        {
            return (nint)(delegate* unmanaged<VkInstance, VkXlibSurfaceCreateInfoKHR*, VkAllocationCallbacks*, VkSurfaceKHR*, VkResult>)&SurfaceHooks.CreateXlibSurface;
        }

        if (name.SequenceEqual("vkDestroySurfaceKHR"u8))
        {
            return (nint)(delegate* unmanaged<VkInstance, VkSurfaceKHR, VkAllocationCallbacks*, void>)&SurfaceHooks.DestroySurface;
        }

        return 0;
    }

    /// <summary>
    /// The device-level functions this layer takes, by name. 0 for any other. Frame generation's swapchains answer more
    /// (<see cref="GeneratedHooks.Function"/>): <c>vkGetSwapchainImagesKHR</c>, <c>vkAcquireNextImageKHR</c> and
    /// <c>vkAcquireNextImage2KHR</c>, <c>vkReleaseSwapchainImagesEXT</c>, <c>vkWaitForPresentKHR</c> and
    /// <c>vkWaitForPresent2KHR</c>, <c>vkGetSwapchainStatusKHR</c> and <c>vkSetHdrMetadataEXT</c>; one is offered only
    /// where the chain below has it (see <see cref="GetDeviceProcAddr"/>), so a function of an extension the game did
    /// not enable stays null.
    /// </summary>
    internal static nint DeviceFunction(ReadOnlySpan<byte> name)
    {
        if (name.SequenceEqual("vkQueuePresentKHR"u8))
        {
            return (nint)(delegate* unmanaged<VkQueue, VkPresentInfoKHR*, VkResult>)&QueuePresent;
        }

        if (name.SequenceEqual("vkGetDeviceProcAddr"u8))
        {
            return (nint)(delegate* unmanaged<nint, byte*, nint>)&GetDeviceProcAddr;
        }

        if (name.SequenceEqual("vkDestroyDevice"u8))
        {
            return (nint)(delegate* unmanaged<VkDevice, VkAllocationCallbacks*, void>)&DestroyDevice;
        }

        if (name.SequenceEqual("vkCreateSwapchainKHR"u8))
        {
            return (nint)(delegate* unmanaged<VkDevice, VkSwapchainCreateInfoKHR*, VkAllocationCallbacks*, VkSwapchainKHR*, VkResult>)&SwapchainHooks.CreateSwapchain;
        }

        if (name.SequenceEqual("vkDestroySwapchainKHR"u8))
        {
            return (nint)(delegate* unmanaged<VkDevice, VkSwapchainKHR, VkAllocationCallbacks*, void>)&SwapchainHooks.DestroySwapchain;
        }

        return GeneratedHooks.Function(name);
    }

    /// <summary>
    /// Adds to <paramref name="adding"/> the names of <paramref name="group"/> the game did not ask for, when the
    /// device has all of them and the features <paramref name="features"/> asks for; true then, whether or not any
    /// were added.
    /// </summary>
    private static bool AddGroup(InstanceState instance, VkPhysicalDevice physicalDevice, byte** asked, uint askedCount, nint[] group, delegate*<InstanceState, VkPhysicalDevice, bool> features, Span<nint> adding, ref int count)
    {
        if (count + group.Length > adding.Length)
        {
            return false;
        }

        Span<bool> offered = stackalloc bool[ExtensionNames.MaxAdded];
        ExtensionNames.Available(instance, physicalDevice, group, offered);
        for (var i = 0; i < group.Length; i++)
        {
            if (!offered[i] && !ExtensionNames.Contains(asked, askedCount, (byte*)group[i]))
            {
                return false;
            }
        }

        // The features are asked about only once the device is known to have the extensions they belong to.
        if (!features(instance, physicalDevice))
        {
            return false;
        }

        foreach (var name in group)
        {
            if (!ExtensionNames.Contains(asked, askedCount, (byte*)name))
            {
                adding[count++] = name;
            }
        }

        return true;
    }

    [UnmanagedCallersOnly]
    private static VkResult CreateInstance(VkInstanceCreateInfo* createInfo, VkAllocationCallbacks* allocator, VkInstance* instance)
    {
        ProcAddr next;
        delegate* unmanaged<VkInstanceCreateInfo*, VkAllocationCallbacks*, VkInstance*, VkResult> create;
        LayerInstanceCreateInfo* link;
        try
        {
            // The loader leaves the chain below this layer in the create info. Take this layer's link and move the
            // list on, so the next layer finds its own.
            link = FindInstanceLink(createInfo);
            if (link == null || link->LayerInfo == null || link->LayerInfo->NextGetInstanceProcAddr == null)
            {
                return VkResult.ErrorInitializationFailed;
            }

            var nextGetInstanceProcAddr = link->LayerInfo->NextGetInstanceProcAddr;
            link->LayerInfo = link->LayerInfo->PNext;
            next = new ProcAddr(nextGetInstanceProcAddr, 0);
            create = (delegate* unmanaged<VkInstanceCreateInfo*, VkAllocationCallbacks*, VkInstance*, VkResult>)next.Get("vkCreateInstance"u8);
            if (create == null)
            {
                return VkResult.ErrorInitializationFailed;
            }
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
            return VkResult.ErrorInitializationFailed;
        }

        // What sharing images with CUDA needs of an instance is Vulkan 1.1's, which every driver frame generation runs
        // on has. VK_KHR_get_surface_capabilities2 is added where the game presents and did not ask for it: present
        // timing depends on it. An instance that will not take it is made as the game asked.
        var asked = createInfo->ppEnabledExtensionNames;
        var askedCount = createInfo->enabledExtensionCount;
        var surfaceCapabilities2 = ExtensionNames.Contains(asked, askedCount, ExtensionNames.SurfaceCapabilities2);
        byte** names = null;
        var withExtension = *createInfo;
        if (!surfaceCapabilities2 && ExtensionNames.Contains(asked, askedCount, ExtensionNames.Surface))
        {
            names = ExtensionNames.With(asked, askedCount, [(nint)ExtensionNames.SurfaceCapabilities2], out var total);
            withExtension.ppEnabledExtensionNames = names;
            withExtension.enabledExtensionCount = total;
        }

        var belowThisLayer = link->LayerInfo;
        var result = create(names != null ? &withExtension : createInfo, allocator, instance);
        NativeMemory.Free(names);
        if (names != null)
        {
            surfaceCapabilities2 = result == VkResult.Success;
            if (result != VkResult.Success)
            {
                link->LayerInfo = belowThisLayer;
                result = create(createInfo, allocator, instance);
            }
        }

        if (result != VkResult.Success || instance == null)
        {
            return result;
        }

        // The log and the settings: nothing the instance depends on, so nothing that may fail its creation.
        try
        {
            LayerRuntime.EnsureStarted();
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
        }

        InstanceState state;
        try
        {
            var application = createInfo->pApplicationInfo;
            state = new InstanceState(*instance, next.For(instance->Handle))
            {
                ApiVersion = application != null && application->apiVersion != 0 ? application->apiVersion : VkVersion.Version_1_0,
                SurfaceCapabilities2 = surfaceCapabilities2,
            };
            LayerState.Instances.Add(DispatchKey.Of(instance->Handle), state);
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
            // Without its state the layer cannot pass this instance's calls on, so the instance cannot be used:
            // destroy it and fail the creation, which an application has to handle anyway.
            Forget(LayerState.Instances, instance->Handle);
            var destroy = (delegate* unmanaged<VkInstance, VkAllocationCallbacks*, void>)next.For(instance->Handle).Get("vkDestroyInstance"u8);
            if (destroy != null)
            {
                destroy(*instance, allocator);
            }

            *instance = default;
            return VkResult.ErrorOutOfHostMemory;
        }

        try
        {
            if (state.IsLogged)
            {
                LayerLog.Buffer.Write(LogLevel.Info, $"instance {state.Number} created ({LayerState.Instances.Count} live){(state.Number == LayerLog.LifecyclesLogged ? "; later instances are not logged" : "")}");
                LayerLog.Flush();
            }
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
        }

        return result;
    }

    /// <summary>Takes a handle's entry out of a table on a failure path, where nothing more may go wrong.</summary>
    private static void Forget<T>(HandleTable<T> table, nint handle)
        where T : class
    {
        try
        {
            table.Remove(DispatchKey.Of(handle));
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    [UnmanagedCallersOnly]
    private static void DestroyInstance(VkInstance instance, VkAllocationCallbacks* allocator)
    {
        InstanceState? state = null;
        try
        {
            if (instance.Handle == 0)
            {
                return;
            }

            // The key is read from the instance's memory, so before it is destroyed.
            state = LayerState.Instances.Remove(DispatchKey.Of(instance.Handle));
            foreach (var surface in state?.Surfaces.Values() ?? [])
            {
                // Surfaces the game should have destroyed first. Their keyboards are no longer looked at.
                LayerControl.OnSurfaceAbandoned(surface);
            }
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
        }

        if (state is null || state.Dispatch.DestroyInstance == null)
        {
            return;
        }

        state.Dispatch.DestroyInstance(instance, allocator);
        try
        {
            if (state.IsLogged)
            {
                LayerLog.Buffer.Write(LogLevel.Info, $"instance {state.Number} destroyed ({LayerState.Instances.Count} live)");
                LayerLog.Flush();
            }
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    [UnmanagedCallersOnly]
    private static VkResult CreateDevice(VkPhysicalDevice physicalDevice, VkDeviceCreateInfo* createInfo, VkAllocationCallbacks* allocator, VkDevice* device)
    {
        delegate* unmanaged<nint, byte*, nint> nextGetDeviceProcAddr;
        delegate* unmanaged<VkPhysicalDevice, VkDeviceCreateInfo*, VkAllocationCallbacks*, VkDevice*, VkResult> create;
        LayerDeviceCreateInfo* link;
        LayerDeviceLink* belowThisLayer;
        InstanceState? instance;
        var withExtensions = createInfo == null ? default : *createInfo;
        byte** names = null;
        string[] added = [];
        QueueRequest[] queueRequests = [];
        nint setLoaderData = 0;
        DeviceAdditions? additions = null;
        string? noGeneration = "the game's device does not present";
        try
        {
            link = FindDeviceLink(createInfo);
            if (link == null || link->LayerInfo == null
                || link->LayerInfo->NextGetInstanceProcAddr == null || link->LayerInfo->NextGetDeviceProcAddr == null)
            {
                return VkResult.ErrorInitializationFailed;
            }

            var nextGetInstanceProcAddr = link->LayerInfo->NextGetInstanceProcAddr;
            nextGetDeviceProcAddr = link->LayerInfo->NextGetDeviceProcAddr;
            link->LayerInfo = link->LayerInfo->PNext;
            belowThisLayer = link->LayerInfo;

            // A physical device has its instance's dispatch key.
            instance = LayerState.Instances.Find(DispatchKey.Of(physicalDevice.Handle));
            create = (delegate* unmanaged<VkPhysicalDevice, VkDeviceCreateInfo*, VkAllocationCallbacks*, VkDevice*, VkResult>)
                new ProcAddr(nextGetInstanceProcAddr, instance?.Instance.Handle ?? 0).Get("vkCreateDevice"u8);
            if (create == null)
            {
                return VkResult.ErrorInitializationFailed;
            }

            // What cannot be had once the device exists: the loader's callback for objects a layer fetches itself,
            // and which queues the game asked for.
            setLoaderData = FindLoaderDataCallback(createInfo);
            queueRequests = QueueRequestsOf(createInfo);

            // A device that will present gets the extensions the layer uses (ExtensionNames.ForDevice), where the
            // driver has them and the game did not ask. Frame generation also asks here for what is not an extension:
            // a queue of its own (another entry in pQueueCreateInfos, or one more queue in a family's) and the
            // timelineSemaphore feature (in the chain's Vulkan 1.2 features, or a structure of its own below 1.2),
            // into withExtensions and copies of what it changes, which are freed with names.
            var asked = createInfo->ppEnabledExtensionNames;
            var askedCount = createInfo->enabledExtensionCount;
            if (instance is not null && askedCount <= ExtensionNames.MaxNames && ExtensionNames.Contains(asked, askedCount, ExtensionNames.Swapchain))
            {
                var wanted = ExtensionNames.ForDevice(instance, physicalDevice);
                noGeneration = wanted.Length == 0 ? "the device, or the Vulkan version the game asked for, is below 1.1" : null;
                if (wanted.Length is > 0 and <= ExtensionNames.MaxAdded)
                {
                    Span<bool> there = stackalloc bool[ExtensionNames.MaxAdded];
                    ExtensionNames.Available(instance, physicalDevice, wanted, there);
                    Span<nint> adding = stackalloc nint[ExtensionNames.MaxAdded];
                    var count = 0;
                    for (var i = 0; i < wanted.Length && noGeneration is null; i++)
                    {
                        if (ExtensionNames.Contains(asked, askedCount, (byte*)wanted[i]))
                        {
                            continue;
                        }

                        if (!there[i])
                        {
                            noGeneration = $"the driver does not have {ExtensionNames.Text(wanted[i])}";
                            break;
                        }

                        adding[count++] = wanted[i];
                    }

                    // All of it or nothing: a device frames cannot be generated on is made as the game asked.
                    if (noGeneration is null)
                    {
                        additions = DeviceAdditions.Plan(instance, physicalDevice, createInfo, out noGeneration);
                    }

                    // Where the device has them, each group whole: present waits (frames shown in step with the
                    // display) and present timing (the display's refresh duration, which needs the instance's
                    // VK_KHR_get_surface_capabilities2 too, and present ids: a driver learns the refresh duration
                    // from presents it is asked to tell of).
                    if (additions is not null)
                    {
                        additions.PresentWait = AddGroup(instance, physicalDevice, asked, askedCount, ExtensionNames.PresentWaitGroup, &DeviceAdditions.HasPresentWait, adding, ref count);
                        additions.PresentTiming = additions.PresentWait && instance.SurfaceCapabilities2
                            && AddGroup(instance, physicalDevice, asked, askedCount, ExtensionNames.PresentTimingGroup, &DeviceAdditions.HasPresentTiming, adding, ref count);
                    }

                    if (additions is not null && count != 0)
                    {
                        names = ExtensionNames.With(asked, askedCount, adding[..count], out var total);
                        withExtensions.ppEnabledExtensionNames = names;
                        withExtensions.enabledExtensionCount = total;
                        added = new string[count];
                        for (var i = 0; i < count; i++)
                        {
                            added[i] = ExtensionNames.Text(adding[i]);
                        }
                    }

                    additions?.Apply(&withExtensions);
                }
            }
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
            additions?.Undo();
            NativeMemory.Free(names);
            return VkResult.ErrorInitializationFailed;
        }

        var changed = names != null || additions is not null;
        var result = create(physicalDevice, changed ? &withExtensions : createInfo, allocator, device);
        additions?.Undo();
        NativeMemory.Free(names);
        if (changed && result != VkResult.Success)
        {
            // As the game asked, with the chain put back to where this layer left it: what the device would not take
            // is the layer's to do without, and an error of the game's own comes back the same.
            noGeneration = $"the device could not be made with frame generation's queue, feature and extensions: {result}";
            added = [];
            additions = null;
            link->LayerInfo = belowThisLayer;
            result = create(physicalDevice, createInfo, allocator, device);
        }

        if (result != VkResult.Success || device == null)
        {
            return result;
        }

        var next = new ProcAddr(nextGetDeviceProcAddr, device->Handle);
        DeviceState state;
        var replaced = false;
        try
        {
            // The layer's queue is one the loader did not hand out: it is shown to the loader before anything is
            // submitted to it.
            VkQueue layerQueue = default;
            if (additions is not null)
            {
                var getQueue = (delegate* unmanaged<VkDevice, uint, uint, VkQueue*, void>)next.Get("vkGetDeviceQueue"u8);
                if (getQueue != null)
                {
                    getQueue(*device, additions.QueueFamily, additions.QueueIndex, &layerQueue);
                }

                var showLoader = (delegate* unmanaged<VkDevice, void*, VkResult>)setLoaderData;
                if (layerQueue.Handle != 0 && showLoader != null && showLoader(*device, (void*)layerQueue.Handle) != VkResult.Success)
                {
                    layerQueue = default;
                }

                if (layerQueue.Handle == 0)
                {
                    noGeneration = "the layer's queue could not be had";
                }
            }

            state = new DeviceState(*device, next)
            {
                Instance = instance,
                PhysicalDevice = physicalDevice,
                SetLoaderData = setLoaderData,
                QueueRequests = queueRequests,
                AddedExtensions = added,
                LayerQueue = layerQueue,
                LayerQueueFamily = additions?.QueueFamily ?? 0,
                PresentWait = additions?.PresentWait ?? false,
                PresentTiming = additions?.PresentTiming ?? false,
                NoGeneration = layerQueue.Handle != 0 ? null : noGeneration ?? "the device has no queue for the layer",
            };

            // A device before under the same key was destroyed unseen, and its handles may be this one's now:
            // nothing of it is destroyed.
            replaced = LayerState.Devices.Add(DispatchKey.Of(device->Handle), state) is not null;
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
            Forget(LayerState.Devices, device->Handle);
            var destroy = (delegate* unmanaged<VkDevice, VkAllocationCallbacks*, void>)next.Get("vkDestroyDevice"u8);
            if (destroy != null)
            {
                destroy(*device, allocator);
            }

            *device = default;
            return VkResult.ErrorOutOfHostMemory;
        }

        try
        {
            if (replaced)
            {
                LayerLog.Buffer.Write(LogLevel.Warning, $"a device took the place of one whose destruction was not seen");
            }

            if (state.IsLogged)
            {
                var generation = state.NoGeneration is { } why ? $"no frame generation: {why}" : $"layer queue in family {state.LayerQueueFamily}, present wait {(state.PresentWait ? "on" : "off")}, present timing {(state.PresentTiming ? "on" : "off")}";
                LayerLog.Buffer.Write(LogLevel.Info, $"device {state.Number} created ({LayerState.Devices.Count} live), swapchain functions {(state.Dispatch.HasSwapchain ? "present" : "absent")}, extensions added: {(added.Length == 0 ? "none" : string.Join(' ', added))}, {generation}{(state.Number == LayerLog.LifecyclesLogged ? "; later devices are not logged" : "")}");
            }

            if (replaced || state.IsLogged)
            {
                LayerLog.Flush();
            }
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
        }

        return result;
    }

    [UnmanagedCallersOnly]
    private static void DestroyDevice(VkDevice device, VkAllocationCallbacks* allocator)
    {
        DeviceState? state = null;
        try
        {
            if (device.Handle == 0)
            {
                return;
            }

            state = LayerState.Devices.Remove(DispatchKey.Of(device.Handle));
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
        }

        if (state is null || state.Dispatch.DestroyDevice == null)
        {
            return;
        }

        try
        {
            // Swapchains the game never destroyed: what the layer made for them goes before the device does.
            foreach (var generated in state.Generated.RemoveAll())
            {
                SwapchainHooks.ReleaseGenerated(state, generated, allocator);
            }

            foreach (var plain in state.Plain.RemoveAll())
            {
                SwapchainHooks.ReleasePlain(state, plain);
            }

            state.Generation?.Dispose();
            state.Generation = null;

            SwapchainHooks.Sweep(state, all: true);
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
        }

        state.Dispatch.DestroyDevice(device, allocator);
        try
        {
            // With the last device the control socket goes: there is nothing left to ask about.
            LayerControl.OnDeviceGone();
            if (state.IsLogged)
            {
                // Lines of name=value, which the tests and the benchmark notes read.
                var stats = state.Stats;
                LayerLog.Buffer.Write(LogLevel.Info, $"device {state.Number} destroyed: presents={stats.Presents} measured={stats.Measured} overhead_ns_p50={stats.PercentileNs(0.5)} overhead_ns_p99={stats.PercentileNs(0.99)} overhead_ns_max={stats.MaxNs} overhead_ns_mean={stats.MeanNs}");
                LayerLog.Buffer.Write(LogLevel.Info, $"device {state.Number} destroyed: allocated_bytes={stats.AllocatedBytes} warmup_allocated_bytes={stats.WarmUpAllocatedBytes} collections={GC.CollectionCount(0) - state.CollectionsAtStart}");
                if (state.SwapchainsCreated != 0)
                {
                    LayerLog.Buffer.Write(LogLevel.Info, $"device {state.Number} destroyed: swapchains={state.SwapchainsCreated} swapchains_generated={state.SwapchainsGenerated} swapchains_not_logged={state.SwapchainsNotLogged} swapchains_leaked={state.SwapchainsLeaked} fence_waits={state.FenceWaits}");
                }

                var menu = state.MenuStats;
                if (menu.Presents != 0)
                {
                    // Presents with the menu in them: counted above, timed here, the menu's first ones left out.
                    LayerLog.Buffer.Write(LogLevel.Info, $"device {state.Number} destroyed: menu_presents={menu.Presents} menu_measured={menu.Measured} menu_ns_p50={menu.PercentileNs(0.5)} menu_ns_p99={menu.PercentileNs(0.99)} menu_ns_max={menu.MaxNs} menu_ns_mean={menu.MeanNs}");
                }


                LayerLog.Flush();
            }
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    /// <summary>
    /// The one per-frame function. Nothing here allocates, locks or logs: the device is found by the queue's dispatch
    /// key, which the loader makes the same as its device's.
    /// </summary>
    [UnmanagedCallersOnly]
    private static VkResult QueuePresent(VkQueue queue, VkPresentInfoKHR* presentInfo)
    {
        var entered = MonotonicTime.NowNs;
        var allocatedAtEntry = GC.GetAllocatedBytesForCurrentThread();
        var state = LayerState.Devices.Find(DispatchKey.Of(queue.Handle));
        if (state is null)
        {
            // A queue whose key is no device's: the loader did not set it up as documented. With one device there is
            // no doubt whose it is; that this path was taken at all is said once, so that a broken lookup does not
            // hide behind single-device programs.
            state = LayerState.Devices.Only();
            if (state is not null && LayerState.FirstFallbackLookup())
            {
                NoteFallbackLookup();
            }
        }

        if (state is null || state.Dispatch.QueuePresentKHR == null)
        {
            // Cannot happen while the loader works as documented: this function is only handed out for a device in
            // the table. There is no chain to pass the call to.
            return VkResult.ErrorDeviceLost;
        }

        // First, so that what is asked for over the socket or with a hotkey now is in the settings this present
        // reads. A game the layer was told to pass through has neither: this is the read of a field or two.
        var allocatedControl = LayerControl.OnPresent(state, entered);
        VkResult result;
        long below;
        var withMenu = false;

        // A present that names a swapchain frames are generated for hands the game's frame over (with the menu drawn
        // over it, while it is open there), and the generated frames are presented in its place. What the engine does
        // here, the copy's submission included, is the layer's time.
        if (presentInfo != null && GeneratedHooks.NamesGenerated(state, presentInfo))
        {
            long allocatedAside;
            result = GeneratedHooks.Present(state, queue, presentInfo, &allocatedAside, &withMenu);
            allocatedControl += allocatedAside;
            below = 0;
        }
        else if (LayerMenu.IsOpen && state.Plain.Count != 0 && presentInfo != null)
        {
            // The game's own swapchain, with the menu drawn over the image before it is presented.
            long allocatedAside;
            result = SwapchainHooks.PresentPlain(state, queue, presentInfo, &below, &allocatedAside, &withMenu);
            allocatedControl += allocatedAside;
        }
        else
        {
            var passedOn = MonotonicTime.NowNs;
            result = state.Dispatch.QueuePresentKHR(queue, presentInfo);
            below = MonotonicTime.NowNs - passedOn;
        }

        // What a request over the control socket or a hotkey allocated is its own figure (LayerControl's), and so is
        // what a change made in the menu did (LayerMenu's). A present that had none of these, as nearly all do,
        // allocates nothing at all. A present with the menu in it is timed apart.
        var allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedAtEntry - allocatedControl;
        var left = MonotonicTime.NowNs;
        var took = left - entered - below;
        var number = state.Stats.Record(took, allocated, timed: !withMenu);
        if (withMenu)
        {
            state.MenuStats.Record(took, 0);
        }

        state.CountForRate(left);

        var cycleEvery = LayerRuntime.TestCycleEvery;
        if (cycleEvery > 0 && number % cycleEvery == 0)
        {
            LayerRuntime.TestCycleSettings();
        }

        var collectEvery = LayerRuntime.TestCollectEvery;
        if (collectEvery > 0 && number % collectEvery == 0)
        {
            GC.Collect();
        }

        return result;
    }

    private static void NoteFallbackLookup()
    {
        try
        {
            LayerLog.Buffer.Write(LogLevel.Warning, $"a present came on a queue that belongs to no device the layer knows; it went to the only device there is");
            LayerLog.Flush();
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    [UnmanagedCallersOnly]
    private static VkResult EnumerateInstanceLayerProperties(uint* count, VkLayerProperties* properties) =>
        OwnLayerProperties(count, properties);

    /// <summary>Deprecated in Vulkan, but a layer is still to answer it with itself alone.</summary>
    [UnmanagedCallersOnly]
    private static VkResult EnumerateDeviceLayerProperties(VkPhysicalDevice physicalDevice, uint* count, VkLayerProperties* properties) =>
        OwnLayerProperties(count, properties);

    [UnmanagedCallersOnly]
    private static VkResult EnumerateInstanceExtensionProperties(byte* layerName, uint* count, VkExtensionProperties* properties)
    {
        // Asked about this layer: it adds no instance extensions. Asked about anything else: not this layer's to answer.
        if (!IsThisLayer(layerName))
        {
            return VkResult.ErrorLayerNotPresent;
        }

        if (count != null)
        {
            *count = 0;
        }

        return VkResult.Success;
    }

    [UnmanagedCallersOnly]
    private static VkResult EnumerateDeviceExtensionProperties(VkPhysicalDevice physicalDevice, byte* layerName, uint* count, VkExtensionProperties* properties)
    {
        try
        {
            if (IsThisLayer(layerName))
            {
                if (count != null)
                {
                    *count = 0;
                }

                return VkResult.Success;
            }

            var instance = LayerState.Instances.Find(DispatchKey.Of(physicalDevice.Handle));
            if (instance is null || instance.Dispatch.EnumerateDeviceExtensionProperties == null)
            {
                return VkResult.ErrorInitializationFailed;
            }

            return instance.Dispatch.EnumerateDeviceExtensionProperties(physicalDevice, layerName, count, properties);
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
            return VkResult.ErrorInitializationFailed;
        }
    }

    private static bool IsThisLayer(byte* layerName) =>
        layerName != null && MemoryMarshal.CreateReadOnlySpanFromNullTerminated(layerName).SequenceEqual(LayerIdentity.NameUtf8);

    /// <summary>The usual Vulkan two-call answer, with one element: this layer.</summary>
    private static VkResult OwnLayerProperties(uint* count, VkLayerProperties* properties)
    {
        if (count == null)
        {
            return VkResult.ErrorInitializationFailed;
        }

        if (properties == null)
        {
            *count = 1;
            return VkResult.Success;
        }

        if (*count == 0)
        {
            return VkResult.Incomplete;
        }

        // VkLayerProperties: char layerName[256]; uint32_t specVersion; uint32_t implementationVersion; char description[256].
        const int NameLength = 256;
        var bytes = new Span<byte>(properties, (NameLength * 2) + 8);
        bytes.Clear();
        LayerIdentity.NameUtf8.CopyTo(bytes);
        MemoryMarshal.Write(bytes[NameLength..], LayerIdentity.SpecVersion);
        MemoryMarshal.Write(bytes[(NameLength + 4)..], LayerIdentity.ImplementationVersion);
        LayerIdentity.DescriptionUtf8.CopyTo(bytes[(NameLength + 8)..]);
        *count = 1;
        return VkResult.Success;
    }

    private static LayerInstanceCreateInfo* FindInstanceLink(VkInstanceCreateInfo* createInfo)
    {
        for (var item = createInfo == null ? null : ((ChainHeader*)createInfo)->PNext; item != null; item = item->PNext)
        {
            if (item->SType == LayerInterface.LoaderInstanceCreateInfo && ((LayerInstanceCreateInfo*)item)->Function == LayerFunction.LinkInfo)
            {
                return (LayerInstanceCreateInfo*)item;
            }
        }

        return null;
    }

    /// <summary>
    /// <c>pfnSetDeviceLoaderData</c> from the entry of the create info's chain whose function is
    /// <c>VK_LOADER_DATA_CALLBACK</c>: the same structure as the link, with the union's other member in use. 0 when
    /// the loader passed none.
    /// </summary>
    private static nint FindLoaderDataCallback(VkDeviceCreateInfo* createInfo)
    {
        for (var item = createInfo == null ? null : ((ChainHeader*)createInfo)->PNext; item != null; item = item->PNext)
        {
            if (item->SType == LayerInterface.LoaderDeviceCreateInfo && ((LayerDeviceCreateInfo*)item)->Function == LayerFunction.LoaderDataCallback)
            {
                return (nint)((LayerDeviceCreateInfo*)item)->LayerInfo;
            }
        }

        return 0;
    }

    private static QueueRequest[] QueueRequestsOf(VkDeviceCreateInfo* createInfo)
    {
        var count = createInfo->pQueueCreateInfos == null ? 0u : Math.Min(createInfo->queueCreateInfoCount, 64);
        var requests = new QueueRequest[count];
        for (var i = 0; i < requests.Length; i++)
        {
            var queue = createInfo->pQueueCreateInfos[i];
            requests[i] = new QueueRequest(queue.queueFamilyIndex, queue.queueCount, (uint)queue.flags);
        }

        return requests;
    }

    private static LayerDeviceCreateInfo* FindDeviceLink(VkDeviceCreateInfo* createInfo)
    {
        for (var item = createInfo == null ? null : ((ChainHeader*)createInfo)->PNext; item != null; item = item->PNext)
        {
            if (item->SType == LayerInterface.LoaderDeviceCreateInfo && ((LayerDeviceCreateInfo*)item)->Function == LayerFunction.LinkInfo)
            {
                return (LayerDeviceCreateInfo*)item;
            }
        }

        return null;
    }
}
