// The GL entry points the framework's own OpenGL renderer calls, answered by WebGL2.
// The overlay build points every file under Graphics/OpenGL at this class with
// "using GL = osu.Framework.Platform.Browser.WebGL;", so the renderer itself is unchanged.

using System;
using System.Runtime.InteropServices.JavaScript;
using osuTK;
using osuTK.Graphics;
using osuTK.Graphics.ES30;

namespace osu.Framework.Platform.Browser
{
    internal static unsafe partial class WebGL
    {
        private const string module = "gl";

        #region State

        [JSImport("enable", module)]
        private static partial void enable(int cap);

        [JSImport("disable", module)]
        private static partial void disable(int cap);

        public static void Enable(EnableCap cap) => enable((int)cap);
        public static void Disable(EnableCap cap) => disable((int)cap);

        [JSImport("hint", module)]
        private static partial void hint(int target, int mode);

        public static void Hint(HintTarget target, HintMode mode) => hint((int)target, (int)mode);

        [JSImport("finish", module)]
        public static partial void Finish();

        [JSImport("viewport", module)]
        public static partial void Viewport(int x, int y, int width, int height);

        [JSImport("scissor", module)]
        public static partial void Scissor(int x, int y, int width, int height);

        [JSImport("clear", module)]
        private static partial void clear(int mask);

        public static void Clear(ClearBufferMask mask) => clear((int)mask);

        [JSImport("clearColor", module)]
        private static partial void clearColor(float r, float g, float b, float a);

        public static void ClearColor(Color4 colour) => clearColor(colour.R, colour.G, colour.B, colour.A);

        [JSImport("clearDepth", module)]
        public static partial void ClearDepth(float depth);

        [JSImport("clearStencil", module)]
        public static partial void ClearStencil(int s);

        [JSImport("colorMask", module)]
        public static partial void ColorMask(bool red, bool green, bool blue, bool alpha);

        [JSImport("depthMask", module)]
        public static partial void DepthMask(bool flag);

        [JSImport("depthFunc", module)]
        private static partial void depthFunc(int func);

        public static void DepthFunc(DepthFunction func) => depthFunc((int)func);

        [JSImport("stencilFunc", module)]
        private static partial void stencilFunc(int func, int reference, int mask);

        public static void StencilFunc(StencilFunction func, int reference, int mask) => stencilFunc((int)func, reference, mask);

        [JSImport("stencilOp", module)]
        private static partial void stencilOp(int fail, int zfail, int zpass);

        public static void StencilOp(StencilOp fail, StencilOp zfail, StencilOp zpass) => stencilOp((int)fail, (int)zfail, (int)zpass);

        [JSImport("blendEquationSeparate", module)]
        private static partial void blendEquationSeparate(int rgb, int alpha);

        public static void BlendEquationSeparate(BlendEquationMode modeRGB, BlendEquationMode modeAlpha) => blendEquationSeparate((int)modeRGB, (int)modeAlpha);

        [JSImport("blendFuncSeparate", module)]
        private static partial void blendFuncSeparate(int srcRGB, int dstRGB, int srcAlpha, int dstAlpha);

        public static void BlendFuncSeparate(BlendingFactorSrc srcRGB, BlendingFactorDest dstRGB, BlendingFactorSrc srcAlpha, BlendingFactorDest dstAlpha)
            => blendFuncSeparate((int)srcRGB, (int)dstRGB, (int)srcAlpha, (int)dstAlpha);

        [JSImport("pixelStore", module)]
        private static partial void pixelStore(int name, int value);

        public static void PixelStore(PixelStoreParameter name, int value) => pixelStore((int)name, value);

        #endregion

        #region Queries

        [JSImport("getString", module)]
        private static partial string getString(int name);

        public static string GetString(StringName name) => getString((int)name);

        [JSImport("getExtension", module)]
        private static partial string getExtension(int index);

        public static string GetString(StringNameIndexed name, int index) => getExtension(index);

        [JSImport("getInteger", module)]
        private static partial int getInteger(int name);

        public static int GetInteger(GetPName name) => getInteger((int)name);

        public static void GetInteger(All name, out int value) => value = getInteger((int)name);

        #endregion

        #region Buffers

        [JSImport("createBuffer", module)]
        public static partial int GenBuffer();

        public static void GenBuffers(int count, out int buffer) => buffer = GenBuffer();

        [JSImport("deleteBuffer", module)]
        public static partial void DeleteBuffer(int buffer);

        [JSImport("bindBuffer", module)]
        private static partial void bindBuffer(int target, int buffer);

        public static void BindBuffer(BufferTarget target, int buffer) => bindBuffer((int)target, buffer);

        [JSImport("bindBufferBase", module)]
        private static partial void bindBufferBase(int target, int index, int buffer);

        public static void BindBufferBase(BufferRangeTarget target, int index, int buffer) => bindBufferBase((int)target, index, buffer);

        [JSImport("bufferData", module)]
        private static partial void bufferData(int target, int size, int data, int usage);

        public static void BufferData(BufferTarget target, IntPtr size, IntPtr data, BufferUsageHint usage) => bufferData((int)target, (int)size, (int)data, (int)usage);

        public static void BufferData<T>(BufferTarget target, IntPtr size, ref T data, BufferUsageHint usage) where T : unmanaged
        {
            fixed (T* pointer = &data)
                bufferData((int)target, (int)size, (int)pointer, (int)usage);
        }

        public static void BufferData<T>(BufferTarget target, int size, ref T data, BufferUsageHint usage) where T : unmanaged
            => BufferData(target, (IntPtr)size, ref data, usage);

        public static void BufferData<T>(BufferTarget target, IntPtr size, T[] data, BufferUsageHint usage) where T : unmanaged
        {
            fixed (T* pointer = data)
                bufferData((int)target, (int)size, (int)pointer, (int)usage);
        }

        [JSImport("bufferSubData", module)]
        private static partial void bufferSubData(int target, int offset, int size, int data);

        public static void BufferSubData<T>(BufferTarget target, IntPtr offset, IntPtr size, ref T data) where T : unmanaged
        {
            fixed (T* pointer = &data)
                bufferSubData((int)target, (int)offset, (int)size, (int)pointer);
        }

        public static void BufferSubData<T>(BufferTarget target, IntPtr offset, int size, ref T data) where T : unmanaged
            => BufferSubData(target, offset, (IntPtr)size, ref data);

        #endregion

        #region Vertex arrays and drawing

        [JSImport("createVertexArray", module)]
        public static partial int GenVertexArray();

        [JSImport("deleteVertexArray", module)]
        public static partial void DeleteVertexArray(int array);

        [JSImport("bindVertexArray", module)]
        public static partial void BindVertexArray(int array);

        [JSImport("enableVertexAttribArray", module)]
        public static partial void EnableVertexAttribArray(int index);

        [JSImport("vertexAttribPointer", module)]
        private static partial void vertexAttribPointer(int index, int size, int type, bool normalized, int stride, int offset);

        public static void VertexAttribPointer(int index, int size, VertexAttribPointerType type, bool normalized, int stride, int offset)
            => vertexAttribPointer(index, size, (int)type, normalized, stride, offset);

        public static void VertexAttribPointer(int index, int size, VertexAttribPointerType type, bool normalized, int stride, IntPtr offset)
            => vertexAttribPointer(index, size, (int)type, normalized, stride, (int)offset);

        [JSImport("vertexAttribIPointer", module)]
        private static partial void vertexAttribIPointer(int index, int size, int type, int stride, int offset);

        public static void VertexAttribIPointer(int index, int size, VertexAttribIntegerType type, int stride, IntPtr offset)
            => vertexAttribIPointer(index, size, (int)type, stride, (int)offset);

        [JSImport("drawElements", module)]
        private static partial void drawElements(int mode, int count, int type, int offset);

        public static void DrawElements(PrimitiveType mode, int count, DrawElementsType type, IntPtr offset) => drawElements((int)mode, count, (int)type, (int)offset);

        #endregion

        #region Textures

        [JSImport("createTexture", module)]
        private static partial int createTexture();

        public static void GenTextures(int count, int[] textures)
        {
            for (int i = 0; i < count; i++)
                textures[i] = createTexture();
        }

        [JSImport("deleteTexture", module)]
        private static partial void deleteTexture(int texture);

        public static void DeleteTextures(int count, int[] textures)
        {
            for (int i = 0; i < count; i++)
                deleteTexture(textures[i]);
        }

        [JSImport("activeTexture", module)]
        private static partial void activeTexture(int unit);

        public static void ActiveTexture(TextureUnit unit) => activeTexture((int)unit);

        [JSImport("bindTexture", module)]
        private static partial void bindTexture(int target, int texture);

        public static void BindTexture(TextureTarget target, int texture) => bindTexture((int)target, texture);

        [JSImport("texParameteri", module)]
        private static partial void texParameteri(int target, int name, int value);

        public static void TexParameter(TextureTarget target, TextureParameterName name, int value) => texParameteri((int)target, (int)name, value);

        [JSImport("texImage2D", module)]
        private static partial void texImage2D(int target, int level, int internalFormat, int width, int height, int format, int type, int pixels);

        public static void TexImage2D(TextureTarget2d target, int level, TextureComponentCount internalFormat, int width, int height, int border, PixelFormat format, PixelType type, IntPtr pixels)
            => texImage2D((int)target, level, (int)internalFormat, width, height, (int)format, (int)type, (int)pixels);

        public static void TexImage2D<T>(TextureTarget2d target, int level, TextureComponentCount internalFormat, int width, int height, int border, PixelFormat format, PixelType type, ref T pixels)
            where T : unmanaged
        {
            fixed (T* pointer = &pixels)
                texImage2D((int)target, level, (int)internalFormat, width, height, (int)format, (int)type, (int)pointer);
        }

        [JSImport("texSubImage2D", module)]
        private static partial void texSubImage2D(int target, int level, int x, int y, int width, int height, int format, int type, int pixels);

        public static void TexSubImage2D(TextureTarget2d target, int level, int x, int y, int width, int height, PixelFormat format, PixelType type, IntPtr pixels)
            => texSubImage2D((int)target, level, x, y, width, height, (int)format, (int)type, (int)pixels);

        [JSImport("generateMipmap", module)]
        private static partial void generateMipmap(int target);

        public static void GenerateMipmap(TextureTarget target) => generateMipmap((int)target);

        [JSImport("readPixels", module)]
        private static partial void readPixels(int x, int y, int width, int height, int format, int type, int pixels);

        public static void ReadPixels<T>(int x, int y, int width, int height, PixelFormat format, PixelType type, ref T pixels) where T : unmanaged
        {
            fixed (T* pointer = &pixels)
                readPixels(x, y, width, height, (int)format, (int)type, (int)pointer);
        }

        #endregion

        #region Framebuffers

        [JSImport("createFramebuffer", module)]
        public static partial int GenFramebuffer();

        [JSImport("deleteFramebuffer", module)]
        public static partial void DeleteFramebuffer(int framebuffer);

        [JSImport("bindFramebuffer", module)]
        private static partial void bindFramebuffer(int target, int framebuffer);

        public static void BindFramebuffer(FramebufferTarget target, int framebuffer) => bindFramebuffer((int)target, framebuffer);

        [JSImport("framebufferTexture2D", module)]
        private static partial void framebufferTexture2D(int target, int attachment, int textureTarget, int texture, int level);

        public static void FramebufferTexture2D(FramebufferTarget target, FramebufferAttachment attachment, TextureTarget2d textureTarget, int texture, int level)
            => framebufferTexture2D((int)target, (int)attachment, (int)textureTarget, texture, level);

        [JSImport("invalidateFramebuffer", module)]
        private static partial void invalidateFramebuffer(int target, int attachment);

        public static void InvalidateFramebuffer(FramebufferTarget target, int count, ref FramebufferAttachment attachment)
            => invalidateFramebuffer((int)target, (int)attachment);

        [JSImport("createRenderbuffer", module)]
        public static partial int GenRenderbuffer();

        [JSImport("deleteRenderbuffer", module)]
        public static partial void DeleteRenderbuffer(int renderbuffer);

        [JSImport("bindRenderbuffer", module)]
        private static partial void bindRenderbuffer(int target, int renderbuffer);

        public static void BindRenderbuffer(RenderbufferTarget target, int renderbuffer) => bindRenderbuffer((int)target, renderbuffer);

        [JSImport("renderbufferStorage", module)]
        private static partial void renderbufferStorage(int target, int format, int width, int height);

        public static void RenderbufferStorage(RenderbufferTarget target, RenderbufferInternalFormat format, int width, int height)
            => renderbufferStorage((int)target, (int)format, width, height);

        [JSImport("framebufferRenderbuffer", module)]
        private static partial void framebufferRenderbuffer(int target, int attachment, int renderbufferTarget, int renderbuffer);

        public static void FramebufferRenderbuffer(FramebufferTarget target, FramebufferAttachment attachment, RenderbufferTarget renderbufferTarget, int renderbuffer)
            => framebufferRenderbuffer((int)target, (int)attachment, (int)renderbufferTarget, renderbuffer);

        #endregion

        #region Shaders

        [JSImport("createShader", module)]
        private static partial int createShader(int type);

        public static int CreateShader(ShaderType type) => createShader((int)type);

        [JSImport("deleteShader", module)]
        public static partial void DeleteShader(int shader);

        [JSImport("shaderSource", module)]
        public static partial void ShaderSource(int shader, string source);

        [JSImport("compileShader", module)]
        public static partial void CompileShader(int shader);

        [JSImport("getShaderParameter", module)]
        private static partial int getShaderParameter(int shader, int name);

        public static void GetShader(int shader, ShaderParameter name, out int value) => value = getShaderParameter(shader, (int)name);

        [JSImport("getShaderInfoLog", module)]
        public static partial string GetShaderInfoLog(int shader);

        [JSImport("createProgram", module)]
        public static partial int CreateProgram();

        [JSImport("deleteProgram", module)]
        public static partial void DeleteProgram(int program);

        [JSImport("attachShader", module)]
        public static partial void AttachShader(int program, int shader);

        [JSImport("detachShader", module)]
        public static partial void DetachShader(int program, int shader);

        [JSImport("linkProgram", module)]
        public static partial void LinkProgram(int program);

        [JSImport("getProgramParameter", module)]
        private static partial int getProgramParameter(int program, int name);

        public static void GetProgram(int program, GetProgramParameterName name, out int value) => value = getProgramParameter(program, (int)name);

        [JSImport("getProgramInfoLog", module)]
        public static partial string GetProgramInfoLog(int program);

        [JSImport("useProgram", module)]
        public static partial void UseProgram(int program);

        [JSImport("getUniformLocation", module)]
        public static partial int GetUniformLocation(int program, string name);

        [JSImport("getUniformBlockIndex", module)]
        public static partial int GetUniformBlockIndex(int program, string name);

        [JSImport("uniformBlockBinding", module)]
        public static partial void UniformBlockBinding(int program, int index, int binding);

        [JSImport("uniform1i", module)]
        public static partial void Uniform1(int location, int value);

        [JSImport("uniform1f", module)]
        public static partial void Uniform1(int location, float value);

        [JSImport("uniform2f", module)]
        private static partial void uniform2f(int location, float x, float y);

        public static void Uniform2(int location, ref Vector2 value) => uniform2f(location, value.X, value.Y);

        [JSImport("uniform3f", module)]
        private static partial void uniform3f(int location, float x, float y, float z);

        public static void Uniform3(int location, ref Vector3 value) => uniform3f(location, value.X, value.Y, value.Z);

        [JSImport("uniform4f", module)]
        private static partial void uniform4f(int location, float x, float y, float z, float w);

        public static void Uniform4(int location, ref Vector4 value) => uniform4f(location, value.X, value.Y, value.Z, value.W);

        [JSImport("uniformMatrix", module)]
        private static partial void uniformMatrix(int location, int size, bool transpose, int data);

        public static void UniformMatrix2(int location, bool transpose, ref Matrix2 matrix)
        {
            fixed (Matrix2* pointer = &matrix)
                uniformMatrix(location, 2, transpose, (int)pointer);
        }

        public static void UniformMatrix3(int location, bool transpose, ref Matrix3 matrix)
        {
            fixed (Matrix3* pointer = &matrix)
                uniformMatrix(location, 3, transpose, (int)pointer);
        }

        public static void UniformMatrix4(int location, bool transpose, ref Matrix4 matrix)
        {
            fixed (Matrix4* pointer = &matrix)
                uniformMatrix(location, 4, transpose, (int)pointer);
        }

        #endregion
    }
}
