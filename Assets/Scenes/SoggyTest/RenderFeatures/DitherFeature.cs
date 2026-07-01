using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Rendering.RenderGraphModule;

public class DitherFeature : ScriptableRendererFeature
{
    public RenderPassEvent injectionPoint = RenderPassEvent.AfterRendering;
    public Material passMaterial;
    public ScriptableRenderPassInput requirements = ScriptableRenderPassInput.Color;
    private static MaterialPropertyBlock s_SharedPropertyBlock = null;


    DitherEffectPass m_pass;

    public override void Create()
    {
        m_pass = new DitherEffectPass(passMaterial, name);
        // Configures where the render pass should be injected.
        m_pass.renderPassEvent = injectionPoint;
        m_pass.ConfigureInput(requirements);
    }

    public void OnEnable()
    {
        if (s_SharedPropertyBlock != null)
            s_SharedPropertyBlock = new MaterialPropertyBlock();
    }

    // Here you can inject one or multiple render passes in the renderer.
    // This method is called when setting up the renderer once per-camera.
    public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
    {
        renderer.EnqueuePass(m_pass);
    }

    class DitherEffectPass : ScriptableRenderPass
    {
        private string m_PassName;
        private ProfilingSampler m_Sampler;
        private Material m_Material;
        private static readonly int m_BlitTextureID = Shader.PropertyToID("_BlitTexture");
        private static readonly int m_BlitScaleBiasID = Shader.PropertyToID("_BlitScaleBias");

        /////// NON Render Graph ONLY ////////
        private RTHandle m_CopiedColor;
        //////////////////////////////////////


        /////// Render Graph ONLY ////////
        private PassData m_PassData;
        // This class stores the data needed by the RenderGraph pass.
        // It is passed as a parameter to the delegate function that executes the RenderGraph pass.
        private class PassData
        {
            internal Material material;
            internal TextureHandle sampledTexture;
        }
        private static Material s_FrameBufferFetchMaterial;
        //////////////////////////////////////


        public DitherEffectPass(Material mat, string name)
        {
            m_PassName = name;
            m_Material = mat;

            m_Sampler ??= new ProfilingSampler(GetType().Name + "_" + name);

            s_FrameBufferFetchMaterial ??= UnityEngine.Resources.Load("FrameBufferFetch") as Material;
        }

        [System.Obsolete]
        // NON render Graph ONLY
        public override void OnCameraSetup(CommandBuffer cmd, ref RenderingData renderingData)
        {
            ReAllocate(renderingData.cameraData.cameraTargetDescriptor);
        }

        internal void ReAllocate(RenderTextureDescriptor desc)
        {
            desc.msaaSamples = 1;
            desc.depthBufferBits = (int)DepthBits.None;
            RenderingUtils.ReAllocateHandleIfNeeded(ref m_CopiedColor, desc, name: "_FullScreenPassColorCopy");
        }

        public void Dispose()
        {
            m_CopiedColor?.Release();
        }

        private static void ExecuteCopyColorPass(RasterCommandBuffer cmd, RTHandle sampledTexture)
        {
            // NON Render Graph and Render Graph with no optimization
            if (sampledTexture != null)
            {
                Blitter.BlitTexture(cmd, sampledTexture, new Vector4(1, 1, 0, 0), 0.0f, false);
            }
            else
            {
                cmd.DrawProcedural(Matrix4x4.identity, s_FrameBufferFetchMaterial, 1, MeshTopology.Triangles, 3, 1); //todo: unfinished line
            }
        }

        // This static method is passed as the RenderFunc delegate to the RenderGraph render pass.
        // It is used to execute draw commands.
        static void ExecuteMainPass(RasterCommandBuffer cmd, Material material, RTHandle sampledTexture)
        {
            s_SharedPropertyBlock.Clear();
            if (sampledTexture != null)
                s_SharedPropertyBlock.SetTexture(m_BlitTextureID, sampledTexture);

            s_SharedPropertyBlock.SetVector(m_BlitScaleBiasID, new Vector4(1, 1, 0, 0));

            cmd.DrawProcedural(Matrix4x4.identity, material, 0, MeshTopology.Triangles, 3, 1, s_SharedPropertyBlock);//todo: unfinished line ?
        }

        private static bool IsInRangeOfUnitySphere()
        {
            var stack = VolumeManager.instance.stack;
            var customEffect = stack.GetComponent<SphereVolumeComponent>();
            // Only process if the effect is active
            if (customEffect.IsActive())
                return false;

            return true;
        }

        [System.Obsolete]
        public override void Execute(ScriptableRenderContext context, ref RenderingData renderingData)
        {
            //Check if dither effect is active
            if (IsInRangeOfUnitySphere()) return;

            //Retreive urp camera data
            ref var cameraData = ref renderingData.cameraData;

            //Get command buffer from the pool mnd clear it
            CommandBuffer cmd = CommandBufferPool.Get("Custom Post Processing - Dither Effect");
            cmd.Clear();

            using (new ProfilingScope(cmd, profilingSampler))
            {
                // Get the raster command buffer
                RasterCommandBuffer rasterCmd = CommandBufferHelpers.GetRasterCommandBuffer(cmd);

                // Copy Pass
                // Set the render target to the temporary color texture (created in OnCameraSetup())
                CoreUtils.SetRenderTarget(cmd, m_CopiedColor);
                // Execute the copy pass, copying the URP camera color target  to the temp color target
                ExecuteCopyColorPass(rasterCmd, cameraData.renderer.cameraColorTargetHandle);

                // Effect Pass
                // Set the renderer target back to the URP amera color target
                CoreUtils.SetRenderTarget(cmd, cameraData.renderer.cameraColorTargetHandle);
                //Execute the blit pass with the dither effect material, sampling the copied temp color texture
                ExecuteMainPass(rasterCmd, m_Material, m_CopiedColor);
            }

            // Exeute the command buffer and release it
            context.ExecuteCommandBuffer(cmd);
            CommandBufferPool.Release(cmd);
        }



        // RecordRenderGraph is where the RenderGraph handle can be accessed, through which render passes can be added to the graph.
        // FrameData is a context container through which URP resources can be accessed and managed.
        public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
        {
            // var stack = VolumeManager.instance.stack;
            // var customEffect = stack.GetComponent<SphereVolumeComponent>();
            
            // if(!customEffect.IsActive())
            // {
            //     return;
            // }

            //Check if dither effect is active
            if (!IsInRangeOfUnitySphere()) return;

            UniversalResourceData resourceData = frameData.Get<UniversalResourceData>();

            // We need a copy of the color texture as input for the blit with material
            // Retrieving texture descriptor from active color texture after after post process
            var colCopyDesc = renderGraph.GetTextureDesc(resourceData.afterPostProcessColor);
            // changing the name
            colCopyDesc.name = "_TempColorCopy";
            // Requesting the creation of a texture to Render Graph, Render Graph will allocate when needed
            TextureHandle copiedColorTexture = renderGraph.CreateTexture(colCopyDesc);

            // string m_passName = DitherEffectPass(name, );

            // First blit simply copying color to intermediary texture so it can be used as an input in the next pass
            using (var builder = renderGraph.AddRasterRenderPass<PassData>(m_PassName + "_CopyPass", out var passData))
            {
                // Setting up URP active color texture as the source for this pass
                passData.sampledTexture = resourceData.activeColorTexture;

                // Setting input texture to sample
                builder.UseTexture(resourceData.activeColorTexture, AccessFlags.Read);
                // Setting output attachment
                builder.SetRenderAttachment(copiedColorTexture, 0, AccessFlags.Write);

                // Execute step, simple copy
                builder.SetRenderFunc((PassData data, RasterGraphContext rgContext) =>
                {
                    ExecuteCopyColorPass(rgContext.cmd, data.sampledTexture);
                });
            }

            // Second blit with material, applying dither effect
            using (var builder = renderGraph.AddRasterRenderPass<PassData>(m_PassName + "_EffectPass", out var passData))
            {
                // Setting the temp color texture as the source for this pass
                passData.sampledTexture = copiedColorTexture;
                // Setting the material
                passData.material = m_Material;

                // Setting input texture to sample
                builder.UseTexture(copiedColorTexture, AccessFlags.Read);
                // Setting output attachment
                builder.SetRenderAttachment(copiedColorTexture, 0, AccessFlags.Write);

                // Execute step, second blit with the dither effect
                builder.SetRenderFunc((PassData data, RasterGraphContext rgContext) =>
                {
                    ExecuteMainPass(rgContext.cmd, data.material, data.sampledTexture);
                });
            }
        }

    }

}
