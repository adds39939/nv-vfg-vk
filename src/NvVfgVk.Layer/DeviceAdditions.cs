using System.Runtime.InteropServices;
using NvVfgVk.Vulkan.Interop;
using Vortice.Vulkan;

namespace NvVfgVk.Layer;

/// <summary>
/// What frame generation asks of a device as it is created, besides extensions (<see cref="ExtensionNames.ForDevice"/>):
/// a queue of the layer's own, which shows the frames, and the <c>timelineSemaphore</c> feature, which CUDA and the
/// layer's queue are kept in step with; and where the device has them, the <c>presentId</c> and <c>presentWait</c>
/// features, with which the frames are shown in step with the display, and <c>presentTiming</c>, which tells the
/// display's refresh duration. The queue is one more in a family the game asks
/// for where that family has one to spare, or a family's first otherwise; the game's queues keep their indices.
/// <para>
/// The game's create info is not written to, except a feature it left off in a structure of its chain, which is set for
/// the call and put back after it: a structure of the game's cannot be copied without writing to the one before it,
/// and two of one type in a chain are not allowed.
/// </para>
/// </summary>
internal sealed unsafe class DeviceAdditions
{
    private const VkStructureType Vulkan12Features = (VkStructureType)51;
    private const VkStructureType TimelineFeatures = (VkStructureType)1000207000;
    private const VkStructureType PresentIdFeatures = (VkStructureType)1000294001;
    private const VkStructureType PresentWaitFeatures = (VkStructureType)1000248000;
    private const VkStructureType PresentTimingFeatures = (VkStructureType)1000208000;

    /// <summary>The most features set: timelineSemaphore, presentId, presentWait, presentTiming.</summary>
    private const int MostFeatures = 4;

    private VkDeviceQueueCreateInfo* _queues;
    private uint _queueCount;
    private float* _priorities;

    /// <summary>The layer's own feature structures, put first in the chain; each has one VkBool32 after the header.</summary>
    private FeatureStructure* _features;
    private readonly nint[] _patched = new nint[MostFeatures];

    private DeviceAdditions(uint family, uint index)
    {
        QueueFamily = family;
        QueueIndex = index;
    }

    /// <summary>The family of the layer's queue.</summary>
    public uint QueueFamily { get; }

    /// <summary>Its index in the family: after the game's.</summary>
    public uint QueueIndex { get; }

    /// <summary>
    /// The device is made with <c>presentId</c> and <c>presentWait</c> on (and their extensions, which the caller
    /// adds): the device has them. Set by the caller before <see cref="Apply"/>.
    /// </summary>
    public bool PresentWait { get; set; }

    /// <summary>
    /// The device is made with <c>presentTiming</c> on (and the extensions of <see cref="ExtensionNames.PresentTimingGroup"/>,
    /// which the caller adds). Set by the caller before <see cref="Apply"/>.
    /// </summary>
    public bool PresentTiming { get; set; }

    /// <summary>True when the device can have <c>presentTiming</c> on.</summary>
    public static bool HasPresentTiming(InstanceState instance, VkPhysicalDevice physicalDevice)
    {
        var get = instance.Dispatch.GetPhysicalDeviceFeatures2;
        if (get == null)
        {
            return false;
        }

        var timing = new VkPhysicalDevicePresentTimingFeaturesEXT();
        var features = new VkPhysicalDeviceFeatures2 { pNext = &timing };
        get(physicalDevice, &features);
        return timing.presentTiming;
    }

    /// <summary>True when the device can have <c>presentId</c> and <c>presentWait</c> on.</summary>
    public static bool HasPresentWait(InstanceState instance, VkPhysicalDevice physicalDevice)
    {
        var get = instance.Dispatch.GetPhysicalDeviceFeatures2;
        if (get == null)
        {
            return false;
        }

        var wait = new VkPhysicalDevicePresentWaitFeaturesKHR();
        var id = new VkPhysicalDevicePresentIdFeaturesKHR { pNext = &wait };
        var features = new VkPhysicalDeviceFeatures2 { pNext = &id };
        get(physicalDevice, &features);
        return id.presentId && wait.presentWait;
    }

    /// <summary>
    /// What to add to <paramref name="game"/>, or null with <paramref name="why"/> when frames cannot be generated on
    /// the device: no family that draws has a queue left over.
    /// </summary>
    public static DeviceAdditions? Plan(InstanceState instance, VkPhysicalDevice physicalDevice, VkDeviceCreateInfo* game, out string? why)
    {
        why = null;
        var get = instance.Dispatch.GetPhysicalDeviceQueueFamilyProperties;
        if (get == null || game->queueCreateInfoCount > 64 || (game->queueCreateInfoCount != 0 && game->pQueueCreateInfos == null))
        {
            why = "the device's queue families cannot be read";
            return null;
        }

        uint count = 0;
        get(physicalDevice, &count, null);
        count = Math.Min(count, 64);
        var families = stackalloc VkQueueFamilyProperties[(int)count];
        new Span<VkQueueFamilyProperties>(families, (int)count).Clear();
        get(physicalDevice, &count, families);

        // A family that draws, which copies too and presents on every desktop driver: the game's own first, as the
        // queue that presents is usually in it.
        var chosen = -1;
        var entry = -1;
        for (var pass = 0; pass < 2 && chosen < 0; pass++)
        {
            for (var f = 0; f < count && chosen < 0; f++)
            {
                if ((families[f].queueFlags & VkQueueFlags.Graphics) == 0)
                {
                    continue;
                }

                var asked = Asked(game, (uint)f, out var at);
                if ((pass == 0) != (at >= 0) || asked >= families[f].queueCount)
                {
                    continue;
                }

                chosen = f;
                entry = at;
            }
        }

        if (chosen < 0)
        {
            why = "every queue of the families that can draw is the game's";
            return null;
        }

        var additions = new DeviceAdditions((uint)chosen, entry >= 0 ? game->pQueueCreateInfos[entry].queueCount : 0);
        additions.Build(game, entry);
        return additions;
    }

    /// <summary>Puts the additions into <paramref name="copy"/>, a copy of the game's create info, and sets the feature where the game's chain has it off.</summary>
    public void Apply(VkDeviceCreateInfo* copy)
    {
        copy->pQueueCreateInfos = _queues;
        copy->queueCreateInfoCount = _queueCount;

        // Each feature in the game's own structure, if the chain has one; otherwise in one of the layer's, first.
        _features = (FeatureStructure*)NativeMemory.AllocZeroed(MostFeatures, (nuint)sizeof(FeatureStructure));
        var count = 0;
        Set(copy, TimelineFeatures, Vulkan12Features, ref count);
        if (PresentWait)
        {
            Set(copy, PresentIdFeatures, 0, ref count);
            Set(copy, PresentWaitFeatures, 0, ref count);
        }

        if (PresentTiming)
        {
            Set(copy, PresentTimingFeatures, 0, ref count);
        }
    }

    /// <summary>Sets the feature of a structure of type <paramref name="type"/> (or the same in one of <paramref name="core"/>) in the chain, or puts one of the layer's first.</summary>
    private void Set(VkDeviceCreateInfo* copy, VkStructureType type, VkStructureType core, ref int count)
    {
        for (var item = (ChainHeader*)copy->pNext; item != null; item = item->PNext)
        {
            VkBool32* flag = null;
            if (item->SType == type)
            {
                flag = &((FeatureStructure*)item)->Enabled;
            }
            else if (core != 0 && item->SType == core)
            {
                flag = &((VkPhysicalDeviceVulkan12Features*)item)->timelineSemaphore;
            }

            if (flag != null)
            {
                if (!*flag)
                {
                    _patched[count] = (nint)flag;
                    *flag = true;
                }

                count++;
                return;
            }
        }

        var mine = &_features[count++];
        *mine = new FeatureStructure { SType = type, PNext = copy->pNext, Enabled = true };
        copy->pNext = mine;
    }

    /// <summary>Puts back what <see cref="Apply"/> set in the game's chain, and frees what was made. Once the call has returned.</summary>
    public void Undo()
    {
        for (var i = 0; i < _patched.Length; i++)
        {
            if (_patched[i] != 0)
            {
                *(VkBool32*)_patched[i] = false;
                _patched[i] = 0;
            }
        }

        NativeMemory.Free(_features);
        _features = null;
        NativeMemory.Free(_queues);
        _queues = null;
        NativeMemory.Free(_priorities);
        _priorities = null;
    }

    /// <summary>How many queues of <paramref name="family"/> the game asks for without flags, and which of its entries asks; -1 for none.</summary>
    private static uint Asked(VkDeviceCreateInfo* game, uint family, out int entry)
    {
        entry = -1;
        for (var i = 0; i < game->queueCreateInfoCount; i++)
        {
            var q = game->pQueueCreateInfos[i];
            if (q.queueFamilyIndex == family && q.flags == 0)
            {
                entry = i;
                return q.queueCount;
            }
        }

        return 0;
    }

    private void Build(VkDeviceCreateInfo* game, int entry)
    {
        var count = game->queueCreateInfoCount;
        _queueCount = entry >= 0 ? count : count + 1;
        _queues = (VkDeviceQueueCreateInfo*)NativeMemory.AllocZeroed(_queueCount, (nuint)sizeof(VkDeviceQueueCreateInfo));
        for (var i = 0; i < count; i++)
        {
            _queues[i] = game->pQueueCreateInfos[i];
        }

        // The family's priorities with one more for the layer's queue, at the highest: it shows every frame on time.
        var priorities = entry >= 0 ? _queues[entry].queueCount + 1 : 1;
        _priorities = (float*)NativeMemory.Alloc(priorities, sizeof(float));
        for (var i = 0u; i < priorities - 1; i++)
        {
            _priorities[i] = _queues[entry].pQueuePriorities == null ? 1f : _queues[entry].pQueuePriorities[i];
        }

        _priorities[priorities - 1] = 1f;
        if (entry >= 0)
        {
            _queues[entry].queueCount = priorities;
            _queues[entry].pQueuePriorities = _priorities;
        }
        else
        {
            _queues[count] = new VkDeviceQueueCreateInfo { queueFamilyIndex = QueueFamily, queueCount = 1, pQueuePriorities = _priorities };
        }
    }

    /// <summary>
    /// A feature structure whose first member is the one set: <c>VkPhysicalDeviceTimelineSemaphoreFeatures</c>,
    /// <c>...PresentIdFeaturesKHR</c>, <c>...PresentWaitFeaturesKHR</c>, <c>...PresentTimingFeaturesEXT</c> (whose two
    /// after it are left off: the layer's own is as long as the longest).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct FeatureStructure
    {
        public VkStructureType SType;
        public void* PNext;
        public VkBool32 Enabled;
        public VkBool32 Second;
        public VkBool32 Third;
    }
}
