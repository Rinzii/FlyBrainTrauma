#include "activity.hpp"

#import <MetalPerformanceShadersGraph/MetalPerformanceShadersGraph.h>

#include <mutex>

namespace fbt::activity
{
    namespace
    {
        struct Correlation
        {
            id<MTLDevice> device;
            id<MTL4CommandQueue> queue;
            MPSGraphExecutable *program;
            MPSShape *shape;

            bool prepare(std::uint32_t channels, std::uint32_t samples)
            {
                MPSShape *dimensions = @[@(channels), @(samples)];
                if (program && [shape isEqualToArray:dimensions])
                {
                    return true;
                }

                if (!queue)
                {
                    device = MTLCreateSystemDefaultDevice();
                    if (![device supportsFamily:MTLGPUFamilyMetal4])
                    {
                        return false;
                    }

                    queue = [device newMTL4CommandQueue];
                }

                MPSGraph *graph = [MPSGraph new];
                graph.options = MPSGraphOptionsSynchronizeResults;
                auto *input = [graph placeholderWithShape:dimensions dataType:MPSDataTypeFloat32 name:nil];
                auto *transposed = [graph transposeTensor:input dimension:0 withDimension:1 name:nil];
                auto *product = [graph matrixMultiplicationWithPrimaryTensor:input secondaryTensor:transposed name:nil];
                auto *type = [[MPSGraphShapedType alloc] initWithShape:dimensions dataType:MPSDataTypeFloat32];

                shape = dimensions;
                program = [graph compileWithDevice:[MPSGraphDevice deviceWithMTLDevice:device]
                                             feeds:@{input: type}
                                     targetTensors:@[product]
                                  targetOperations:nil
                             compilationDescriptor:nil];
                return program && queue;
            }
        };
    }

    bool mps(const float *rows, std::uint32_t channels, std::uint32_t samples, float *matrix)
    {
        @autoreleasepool
        {
            static std::mutex mutex;
            const std::lock_guard lock(mutex);
            static Correlation cache;
            @try
            {
                if (!cache.prepare(channels, samples))
                {
                    return false;
                }

                auto source = [cache.device newBufferWithBytes:rows length:channels * samples * sizeof(float) options:MTLResourceStorageModeShared];
                if (!source)
                {
                    return false;
                }

                auto *input = [[MPSGraphTensorData alloc] initWithMTLBuffer:source shape:cache.shape dataType:MPSDataTypeFloat32];
                auto *outputs = [cache.program runWithMTL4CommandQueue:cache.queue inputsArray:@[input] resultsArray:nil executionDescriptor:nil];
                auto *coefficients = outputs.firstObject.mpsndarray;
                if (!coefficients)
                {
                    return false;
                }

                [coefficients readBytes:matrix strideBytes:nil];
                return true;
            }
            @catch (NSException *)
            {
                cache.program = nil;
                return false;
            }
        }
    }
}
