// The GL entry points the framework's own OpenGL renderer calls, answered by WebGL2.
// The overlay build points every file under Graphics/OpenGL at this class with
// "using GL = osu.Framework.Platform.Browser.WebGL;", so the renderer itself is unchanged.
//
// Performance design for WebAssembly:
//   1. Redundant GL state calls are filtered on the C# side before crossing into JS.
//   2. Void GL commands and small buffer/uniform uploads are batched into permanently pinned
//      command + byte staging buffers and flushed to JS in a single call per frame (at
//      SwapBuffers) or before any synchronous/returning GL call.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.JavaScript;
using osuTK;
using osuTK.Graphics;
using osuTK.Graphics.ES30;

namespace osu.Framework.Platform.Browser
{
    internal static unsafe partial class WebGL
    {
        private const string module = "gl";

        // Command buffer opcodes (must stay in sync with wwwroot/gl.js).
        private const int OP_ENABLE = 1;
        private const int OP_DISABLE = 2;
        private const int OP_HINT = 3;
        private const int OP_VIEWPORT = 4;
        private const int OP_SCISSOR = 5;
        private const int OP_CLEAR = 6;
        private const int OP_CLEAR_COLOR = 7;
        private const int OP_CLEAR_DEPTH = 8;
        private const int OP_CLEAR_STENCIL = 9;
        private const int OP_COLOR_MASK = 10;
        private const int OP_DEPTH_MASK = 11;
        private const int OP_DEPTH_FUNC = 12;
        private const int OP_STENCIL_FUNC = 13;
        private const int OP_STENCIL_OP = 14;
        private const int OP_BLEND_EQ_SEP = 15;
        private const int OP_BLEND_FUNC_SEP = 16;
        private const int OP_PIXEL_STORE = 17;
        private const int OP_BIND_BUFFER = 18;
        private const int OP_BIND_BUFFER_BASE = 19;
        private const int OP_BUFFER_DATA_ZERO = 20;
        private const int OP_BUFFER_DATA_INLINE = 21;
        private const int OP_BUFFER_SUB_INLINE = 22;
        private const int OP_BIND_VAO = 23;
        private const int OP_ENABLE_ATTRIB = 24;
        private const int OP_VERTEX_ATTRIB_PTR = 25;
        private const int OP_VERTEX_ATTRIB_IPTR = 26;
        private const int OP_DRAW_ELEMENTS = 27;
        private const int OP_ACTIVE_TEXTURE = 28;
        private const int OP_BIND_TEXTURE = 29;
        private const int OP_TEX_PARAM_I = 30;
        private const int OP_GENERATE_MIPMAP = 31;
        private const int OP_BIND_FRAMEBUFFER = 32;
        private const int OP_FB_TEXTURE_2D = 33;
        private const int OP_INVALIDATE_FB = 34;
        private const int OP_BIND_RENDERBUFFER = 35;
        private const int OP_RB_STORAGE = 36;
        private const int OP_FB_RENDERBUFFER = 37;
        private const int OP_USE_PROGRAM = 38;
        private const int OP_UNIFORM_BLOCK_BIND = 39;
        private const int OP_UNIFORM_1I = 40;
        private const int OP_UNIFORM_1F = 41;
        private const int OP_UNIFORM_2F = 42;
        private const int OP_UNIFORM_3F = 43;
        private const int OP_UNIFORM_4F = 44;
        private const int OP_UNIFORM_MATRIX = 45;

        private const int CMD_CAPACITY = 16384;
        private const int DATA_CAPACITY = 524288;

        // Permanently pinned on the POH so their linear-memory addresses never move.
        private static readonly int[] cmdBuf = GC.AllocateArray<int>(CMD_CAPACITY, pinned: true);
        private static readonly byte[] dataBuf = GC.AllocateArray<byte>(DATA_CAPACITY, pinned: true);
        private static readonly int* cmdPtr = (int*)Unsafe.AsPointer(ref cmdBuf[0]);
        private static readonly byte* dataPtr = (byte*)Unsafe.AsPointer(ref dataBuf[0]);

        private static int cmdPos;
        private static int dataPos;

        [JSImport("flush", module)]
        private static partial void flushNative(int cmdPointer, int cmdLength, int dataPointer);

        public static void Flush()
        {
            if (cmdPos == 0)
                return;

            int count = cmdPos;
            cmdPos = 0;
            dataPos = 0;
            flushNative((int)cmdPtr, count, (int)dataPtr);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ensureCmd(int intsNeeded)
        {
            if (cmdPos + intsNeeded > CMD_CAPACITY)
                Flush();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int stageData(void* src, int byteLength)
        {
            int aligned = (dataPos + 3) & ~3;
            if (aligned + byteLength > DATA_CAPACITY)
            {
                Flush();
                aligned = 0;
            }

            if (byteLength > 0)
                System.Buffer.MemoryCopy(src, dataPtr + aligned, DATA_CAPACITY - aligned, byteLength);

            dataPos = aligned + byteLength;
            return aligned;
        }

        #region State Cache

        private const int GL_TEXTURE0 = 0x84C0;
        private const int GL_TEXTURE_2D = 0x0DE1;
        private const int GL_ARRAY_BUFFER = 0x8892;
        private const int GL_UNIFORM_BUFFER = 0x8A11;
        private const int GL_FRAMEBUFFER = 0x8D40;
        private const int GL_RENDERBUFFER = 0x8D41;

        private static int activeTextureUnit = GL_TEXTURE0;
        private static readonly int[] boundTextures2D = new int[16];
        private static int boundArrayBuffer = -1;
        private static int boundUniformBuffer = -1;
        private static readonly int[] boundUboBase = { -1, -1, -1, -1, -1, -1, -1, -1 };
        private static int boundVao = -1;
        private static int currentProgram = -1;
        private static int boundFramebuffer = -1;
        private static int boundRenderbuffer = -1;

        // (program << 32) | blockIndex -> bindingPoint
        private static readonly Dictionary<long, int> uniformBlockBindings = new Dictionary<long, int>(64);

        private static bool hasViewport;
        private static int vpX, vpY, vpW, vpH;

        private static bool hasScissor;
        private static int scX, scY, scW, scH;

        // -1 = unknown, 0 = disabled, 1 = enabled
        private static sbyte capBlend = -1;
        private static sbyte capScissor = -1;
        private static sbyte capDepth = -1;
        private static sbyte capStencil = -1;

        private static int blendEqRgb = -1, blendEqAlpha = -1;
        private static int blendSrcRgb = -1, blendDstRgb = -1, blendSrcA = -1, blendDstA = -1;
        private static sbyte cachedColorMask = -1;
        private static sbyte cachedDepthMask = -1;
        private static int cachedDepthFunc = -1;

        private static bool hasStencilFunc;
        private static int stFunc, stRef, stMask;
        private static bool hasStencilOp;
        private static int stFail, stZFail, stZPass;

        private static bool hasClearColor;
        private static float clR, clG, clB, clA;
        private static bool hasClearDepth;
        private static float clDepth;
        private static bool hasClearStencil;
        private static int clStencil;

        private static int cachedUnpackAlignment = 4;

        private static bool tryFilterCap(EnableCap cap, sbyte state)
        {
            switch (cap)
            {
                case EnableCap.Blend:
                    if (capBlend == state) return true;
                    capBlend = state;
                    return false;
                case EnableCap.ScissorTest:
                    if (capScissor == state) return true;
                    capScissor = state;
                    return false;
                case EnableCap.DepthTest:
                    if (capDepth == state) return true;
                    capDepth = state;
                    return false;
                case EnableCap.StencilTest:
                    if (capStencil == state) return true;
                    capStencil = state;
                    return false;
                default:
                    return false;
            }
        }

        #endregion

        #region State

        public static void Enable(EnableCap cap)
        {
            if (tryFilterCap(cap, 1)) return;
            ensureCmd(2);
            int p = cmdPos;
            cmdPtr[p] = OP_ENABLE;
            cmdPtr[p + 1] = (int)cap;
            cmdPos = p + 2;
        }

        public static void Disable(EnableCap cap)
        {
            if (tryFilterCap(cap, 0)) return;
            ensureCmd(2);
            int p = cmdPos;
            cmdPtr[p] = OP_DISABLE;
            cmdPtr[p + 1] = (int)cap;
            cmdPos = p + 2;
        }

        public static void Hint(HintTarget target, HintMode mode)
        {
            ensureCmd(3);
            int p = cmdPos;
            cmdPtr[p] = OP_HINT;
            cmdPtr[p + 1] = (int)target;
            cmdPtr[p + 2] = (int)mode;
            cmdPos = p + 3;
        }

        [JSImport("finish", module)]
        private static partial void finishNative();

        public static void Finish()
        {
            Flush();
            finishNative();
        }

        public static void Viewport(int x, int y, int width, int height)
        {
            if (hasViewport && vpX == x && vpY == y && vpW == width && vpH == height)
                return;

            hasViewport = true;
            vpX = x; vpY = y; vpW = width; vpH = height;

            ensureCmd(5);
            int p = cmdPos;
            cmdPtr[p] = OP_VIEWPORT;
            cmdPtr[p + 1] = x;
            cmdPtr[p + 2] = y;
            cmdPtr[p + 3] = width;
            cmdPtr[p + 4] = height;
            cmdPos = p + 5;
        }

        public static void Scissor(int x, int y, int width, int height)
        {
            if (hasScissor && scX == x && scY == y && scW == width && scH == height)
                return;

            hasScissor = true;
            scX = x; scY = y; scW = width; scH = height;

            ensureCmd(5);
            int p = cmdPos;
            cmdPtr[p] = OP_SCISSOR;
            cmdPtr[p + 1] = x;
            cmdPtr[p + 2] = y;
            cmdPtr[p + 3] = width;
            cmdPtr[p + 4] = height;
            cmdPos = p + 5;
        }

        public static void Clear(ClearBufferMask mask)
        {
            ensureCmd(2);
            int p = cmdPos;
            cmdPtr[p] = OP_CLEAR;
            cmdPtr[p + 1] = (int)mask;
            cmdPos = p + 2;
        }

        public static void ClearColor(Color4 colour)
        {
            if (hasClearColor && clR == colour.R && clG == colour.G && clB == colour.B && clA == colour.A)
                return;

            hasClearColor = true;
            clR = colour.R; clG = colour.G; clB = colour.B; clA = colour.A;

            ensureCmd(5);
            int p = cmdPos;
            cmdPtr[p] = OP_CLEAR_COLOR;
            cmdPtr[p + 1] = BitConverter.SingleToInt32Bits(colour.R);
            cmdPtr[p + 2] = BitConverter.SingleToInt32Bits(colour.G);
            cmdPtr[p + 3] = BitConverter.SingleToInt32Bits(colour.B);
            cmdPtr[p + 4] = BitConverter.SingleToInt32Bits(colour.A);
            cmdPos = p + 5;
        }

        public static void ClearDepth(float depth)
        {
            if (hasClearDepth && clDepth == depth)
                return;

            hasClearDepth = true;
            clDepth = depth;

            ensureCmd(2);
            int p = cmdPos;
            cmdPtr[p] = OP_CLEAR_DEPTH;
            cmdPtr[p + 1] = BitConverter.SingleToInt32Bits(depth);
            cmdPos = p + 2;
        }

        public static void ClearStencil(int s)
        {
            if (hasClearStencil && clStencil == s)
                return;

            hasClearStencil = true;
            clStencil = s;

            ensureCmd(2);
            int p = cmdPos;
            cmdPtr[p] = OP_CLEAR_STENCIL;
            cmdPtr[p + 1] = s;
            cmdPos = p + 2;
        }

        public static void ColorMask(bool red, bool green, bool blue, bool alpha)
        {
            sbyte bits = (sbyte)((red ? 1 : 0) | (green ? 2 : 0) | (blue ? 4 : 0) | (alpha ? 8 : 0));
            if (cachedColorMask == bits)
                return;

            cachedColorMask = bits;

            ensureCmd(2);
            int p = cmdPos;
            cmdPtr[p] = OP_COLOR_MASK;
            cmdPtr[p + 1] = bits;
            cmdPos = p + 2;
        }

        public static void DepthMask(bool flag)
        {
            sbyte v = flag ? (sbyte)1 : (sbyte)0;
            if (cachedDepthMask == v)
                return;

            cachedDepthMask = v;

            ensureCmd(2);
            int p = cmdPos;
            cmdPtr[p] = OP_DEPTH_MASK;
            cmdPtr[p + 1] = v;
            cmdPos = p + 2;
        }

        public static void DepthFunc(DepthFunction func)
        {
            int f = (int)func;
            if (cachedDepthFunc == f)
                return;

            cachedDepthFunc = f;

            ensureCmd(2);
            int p = cmdPos;
            cmdPtr[p] = OP_DEPTH_FUNC;
            cmdPtr[p + 1] = f;
            cmdPos = p + 2;
        }

        public static void StencilFunc(StencilFunction func, int reference, int mask)
        {
            int f = (int)func;
            if (hasStencilFunc && stFunc == f && stRef == reference && stMask == mask)
                return;

            hasStencilFunc = true;
            stFunc = f; stRef = reference; stMask = mask;

            ensureCmd(4);
            int p = cmdPos;
            cmdPtr[p] = OP_STENCIL_FUNC;
            cmdPtr[p + 1] = f;
            cmdPtr[p + 2] = reference;
            cmdPtr[p + 3] = mask;
            cmdPos = p + 4;
        }

        public static void StencilOp(StencilOp fail, StencilOp zfail, StencilOp zpass)
        {
            int f = (int)fail, zf = (int)zfail, zp = (int)zpass;
            if (hasStencilOp && stFail == f && stZFail == zf && stZPass == zp)
                return;

            hasStencilOp = true;
            stFail = f; stZFail = zf; stZPass = zp;

            ensureCmd(4);
            int p = cmdPos;
            cmdPtr[p] = OP_STENCIL_OP;
            cmdPtr[p + 1] = f;
            cmdPtr[p + 2] = zf;
            cmdPtr[p + 3] = zp;
            cmdPos = p + 4;
        }

        public static void BlendEquationSeparate(BlendEquationMode modeRGB, BlendEquationMode modeAlpha)
        {
            int r = (int)modeRGB, a = (int)modeAlpha;
            if (blendEqRgb == r && blendEqAlpha == a)
                return;

            blendEqRgb = r; blendEqAlpha = a;

            ensureCmd(3);
            int p = cmdPos;
            cmdPtr[p] = OP_BLEND_EQ_SEP;
            cmdPtr[p + 1] = r;
            cmdPtr[p + 2] = a;
            cmdPos = p + 3;
        }

        public static void BlendFuncSeparate(BlendingFactorSrc srcRGB, BlendingFactorDest dstRGB, BlendingFactorSrc srcAlpha, BlendingFactorDest dstAlpha)
        {
            int sr = (int)srcRGB, dr = (int)dstRGB, sa = (int)srcAlpha, da = (int)dstAlpha;
            if (blendSrcRgb == sr && blendDstRgb == dr && blendSrcA == sa && blendDstA == da)
                return;

            blendSrcRgb = sr; blendDstRgb = dr; blendSrcA = sa; blendDstA = da;

            ensureCmd(5);
            int p = cmdPos;
            cmdPtr[p] = OP_BLEND_FUNC_SEP;
            cmdPtr[p + 1] = sr;
            cmdPtr[p + 2] = dr;
            cmdPtr[p + 3] = sa;
            cmdPtr[p + 4] = da;
            cmdPos = p + 5;
        }

        public static void PixelStore(PixelStoreParameter name, int value)
        {
            if (name == PixelStoreParameter.UnpackAlignment)
            {
                if (cachedUnpackAlignment == value) return;
                cachedUnpackAlignment = value;
            }

            ensureCmd(3);
            int p = cmdPos;
            cmdPtr[p] = OP_PIXEL_STORE;
            cmdPtr[p + 1] = (int)name;
            cmdPtr[p + 2] = value;
            cmdPos = p + 3;
        }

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
        private static partial int createBufferNative();

        public static int GenBuffer() => createBufferNative();

        public static void GenBuffers(int count, out int buffer) => buffer = createBufferNative();

        [JSImport("deleteBuffer", module)]
        private static partial void deleteBufferNative(int buffer);

        public static void DeleteBuffer(int buffer)
        {
            Flush();
            if (boundArrayBuffer == buffer) boundArrayBuffer = 0;
            if (boundUniformBuffer == buffer) boundUniformBuffer = 0;
            for (int i = 0; i < boundUboBase.Length; i++)
            {
                if (boundUboBase[i] == buffer) boundUboBase[i] = -1;
            }

            deleteBufferNative(buffer);
        }

        public static void BindBuffer(BufferTarget target, int buffer)
        {
            int t = (int)target;
            if (t == GL_ARRAY_BUFFER)
            {
                if (boundArrayBuffer == buffer) return;
                boundArrayBuffer = buffer;
            }
            else if (t == GL_UNIFORM_BUFFER)
            {
                if (boundUniformBuffer == buffer) return;
                boundUniformBuffer = buffer;
            }

            ensureCmd(3);
            int p = cmdPos;
            cmdPtr[p] = OP_BIND_BUFFER;
            cmdPtr[p + 1] = t;
            cmdPtr[p + 2] = buffer;
            cmdPos = p + 3;
        }

        public static void BindBufferBase(BufferRangeTarget target, int index, int buffer)
        {
            int t = (int)target;
            if (t == GL_UNIFORM_BUFFER && (uint)index < (uint)boundUboBase.Length)
            {
                if (boundUboBase[index] == buffer)
                    return;
                boundUboBase[index] = buffer;
                // Per GLES 3.0 spec, bindBufferBase also binds to the generic target.
                boundUniformBuffer = buffer;
            }

            ensureCmd(4);
            int p = cmdPos;
            cmdPtr[p] = OP_BIND_BUFFER_BASE;
            cmdPtr[p + 1] = t;
            cmdPtr[p + 2] = index;
            cmdPtr[p + 3] = buffer;
            cmdPos = p + 4;
        }

        [JSImport("bufferData", module)]
        private static partial void bufferDataNative(int target, int size, int data, int usage);

        public static void BufferData(BufferTarget target, IntPtr size, IntPtr data, BufferUsageHint usage)
        {
            int byteSize = (int)size;
            if (data == IntPtr.Zero)
            {
                ensureCmd(4);
                int p = cmdPos;
                cmdPtr[p] = OP_BUFFER_DATA_ZERO;
                cmdPtr[p + 1] = (int)target;
                cmdPtr[p + 2] = byteSize;
                cmdPtr[p + 3] = (int)usage;
                cmdPos = p + 4;
                return;
            }

            bufferDataBytes((int)target, byteSize, (void*)data, (int)usage);
        }

        public static void BufferData<T>(BufferTarget target, IntPtr size, ref T data, BufferUsageHint usage) where T : unmanaged
        {
            fixed (T* pointer = &data)
                bufferDataBytes((int)target, (int)size, pointer, (int)usage);
        }

        public static void BufferData<T>(BufferTarget target, int size, ref T data, BufferUsageHint usage) where T : unmanaged
            => BufferData(target, (IntPtr)size, ref data, usage);

        public static void BufferData<T>(BufferTarget target, IntPtr size, T[] data, BufferUsageHint usage) where T : unmanaged
        {
            fixed (T* pointer = data)
                bufferDataBytes((int)target, (int)size, pointer, (int)usage);
        }

        private static void bufferDataBytes(int target, int byteSize, void* ptr, int usage)
        {
            if (byteSize <= DATA_CAPACITY)
            {
                ensureCmd(5);
                int off = stageData(ptr, byteSize);
                int p = cmdPos;
                cmdPtr[p] = OP_BUFFER_DATA_INLINE;
                cmdPtr[p + 1] = target;
                cmdPtr[p + 2] = byteSize;
                cmdPtr[p + 3] = off;
                cmdPtr[p + 4] = usage;
                cmdPos = p + 5;
                return;
            }

            Flush();
            bufferDataNative(target, byteSize, (int)ptr, usage);
        }

        [JSImport("bufferSubData", module)]
        private static partial void bufferSubDataNative(int target, int offset, int size, int data);

        public static void BufferSubData<T>(BufferTarget target, IntPtr offset, IntPtr size, ref T data) where T : unmanaged
        {
            int byteSize = (int)size;
            fixed (T* pointer = &data)
            {
                if (byteSize <= DATA_CAPACITY)
                {
                    ensureCmd(5);
                    int off = stageData(pointer, byteSize);
                    int p = cmdPos;
                    cmdPtr[p] = OP_BUFFER_SUB_INLINE;
                    cmdPtr[p + 1] = (int)target;
                    cmdPtr[p + 2] = (int)offset;
                    cmdPtr[p + 3] = byteSize;
                    cmdPtr[p + 4] = off;
                    cmdPos = p + 5;
                    return;
                }

                Flush();
                bufferSubDataNative((int)target, (int)offset, byteSize, (int)pointer);
            }
        }

        public static void BufferSubData<T>(BufferTarget target, IntPtr offset, int size, ref T data) where T : unmanaged
            => BufferSubData(target, offset, (IntPtr)size, ref data);

        #endregion

        #region Vertex arrays and drawing

        [JSImport("createVertexArray", module)]
        private static partial int createVertexArrayNative();

        public static int GenVertexArray() => createVertexArrayNative();

        [JSImport("deleteVertexArray", module)]
        private static partial void deleteVertexArrayNative(int array);

        public static void DeleteVertexArray(int array)
        {
            Flush();
            if (boundVao == array) boundVao = 0;
            deleteVertexArrayNative(array);
        }

        public static void BindVertexArray(int array)
        {
            if (boundVao == array)
                return;

            boundVao = array;

            ensureCmd(2);
            int p = cmdPos;
            cmdPtr[p] = OP_BIND_VAO;
            cmdPtr[p + 1] = array;
            cmdPos = p + 2;
        }

        public static void EnableVertexAttribArray(int index)
        {
            ensureCmd(2);
            int p = cmdPos;
            cmdPtr[p] = OP_ENABLE_ATTRIB;
            cmdPtr[p + 1] = index;
            cmdPos = p + 2;
        }

        public static void VertexAttribPointer(int index, int size, VertexAttribPointerType type, bool normalized, int stride, int offset)
        {
            ensureCmd(7);
            int p = cmdPos;
            cmdPtr[p] = OP_VERTEX_ATTRIB_PTR;
            cmdPtr[p + 1] = index;
            cmdPtr[p + 2] = size;
            cmdPtr[p + 3] = (int)type;
            cmdPtr[p + 4] = normalized ? 1 : 0;
            cmdPtr[p + 5] = stride;
            cmdPtr[p + 6] = offset;
            cmdPos = p + 7;
        }

        public static void VertexAttribPointer(int index, int size, VertexAttribPointerType type, bool normalized, int stride, IntPtr offset)
            => VertexAttribPointer(index, size, type, normalized, stride, (int)offset);

        public static void VertexAttribIPointer(int index, int size, VertexAttribIntegerType type, int stride, IntPtr offset)
        {
            ensureCmd(6);
            int p = cmdPos;
            cmdPtr[p] = OP_VERTEX_ATTRIB_IPTR;
            cmdPtr[p + 1] = index;
            cmdPtr[p + 2] = size;
            cmdPtr[p + 3] = (int)type;
            cmdPtr[p + 4] = stride;
            cmdPtr[p + 5] = (int)offset;
            cmdPos = p + 6;
        }

        public static void DrawElements(PrimitiveType mode, int count, DrawElementsType type, IntPtr offset)
        {
            ensureCmd(5);
            int p = cmdPos;
            cmdPtr[p] = OP_DRAW_ELEMENTS;
            cmdPtr[p + 1] = (int)mode;
            cmdPtr[p + 2] = count;
            cmdPtr[p + 3] = (int)type;
            cmdPtr[p + 4] = (int)offset;
            cmdPos = p + 5;
        }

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
            Flush();
            for (int i = 0; i < count; i++)
            {
                int id = textures[i];
                for (int u = 0; u < boundTextures2D.Length; u++)
                {
                    if (boundTextures2D[u] == id) boundTextures2D[u] = 0;
                }

                deleteTexture(id);
            }
        }

        public static void ActiveTexture(TextureUnit unit)
        {
            int u = (int)unit;
            if (activeTextureUnit == u)
                return;

            activeTextureUnit = u;

            ensureCmd(2);
            int p = cmdPos;
            cmdPtr[p] = OP_ACTIVE_TEXTURE;
            cmdPtr[p + 1] = u;
            cmdPos = p + 2;
        }

        public static void BindTexture(TextureTarget target, int texture)
        {
            int t = (int)target;
            if (t == GL_TEXTURE_2D)
            {
                int unitIdx = activeTextureUnit - GL_TEXTURE0;
                if ((uint)unitIdx < (uint)boundTextures2D.Length)
                {
                    if (boundTextures2D[unitIdx] == texture)
                        return;
                    boundTextures2D[unitIdx] = texture;
                }
            }

            ensureCmd(3);
            int p = cmdPos;
            cmdPtr[p] = OP_BIND_TEXTURE;
            cmdPtr[p + 1] = t;
            cmdPtr[p + 2] = texture;
            cmdPos = p + 3;
        }

        public static void TexParameter(TextureTarget target, TextureParameterName name, int value)
        {
            ensureCmd(4);
            int p = cmdPos;
            cmdPtr[p] = OP_TEX_PARAM_I;
            cmdPtr[p + 1] = (int)target;
            cmdPtr[p + 2] = (int)name;
            cmdPtr[p + 3] = value;
            cmdPos = p + 4;
        }

        [JSImport("texImage2D", module)]
        private static partial void texImage2D(int target, int level, int internalFormat, int width, int height, int format, int type, int pixels);

        public static void TexImage2D(TextureTarget2d target, int level, TextureComponentCount internalFormat, int width, int height, int border, PixelFormat format, PixelType type, IntPtr pixels)
        {
            Flush();
            texImage2D((int)target, level, (int)internalFormat, width, height, (int)format, (int)type, (int)pixels);
        }

        public static void TexImage2D<T>(TextureTarget2d target, int level, TextureComponentCount internalFormat, int width, int height, int border, PixelFormat format, PixelType type, ref T pixels)
            where T : unmanaged
        {
            Flush();
            fixed (T* pointer = &pixels)
                texImage2D((int)target, level, (int)internalFormat, width, height, (int)format, (int)type, (int)pointer);
        }

        [JSImport("texSubImage2D", module)]
        private static partial void texSubImage2D(int target, int level, int x, int y, int width, int height, int format, int type, int pixels);

        public static void TexSubImage2D(TextureTarget2d target, int level, int x, int y, int width, int height, PixelFormat format, PixelType type, IntPtr pixels)
        {
            Flush();
            texSubImage2D((int)target, level, x, y, width, height, (int)format, (int)type, (int)pixels);
        }

        public static void GenerateMipmap(TextureTarget target)
        {
            ensureCmd(2);
            int p = cmdPos;
            cmdPtr[p] = OP_GENERATE_MIPMAP;
            cmdPtr[p + 1] = (int)target;
            cmdPos = p + 2;
        }

        [JSImport("readPixels", module)]
        private static partial void readPixels(int x, int y, int width, int height, int format, int type, int pixels);

        public static void ReadPixels<T>(int x, int y, int width, int height, PixelFormat format, PixelType type, ref T pixels) where T : unmanaged
        {
            Flush();
            fixed (T* pointer = &pixels)
                readPixels(x, y, width, height, (int)format, (int)type, (int)pointer);
        }

        #endregion

        #region Framebuffers

        [JSImport("createFramebuffer", module)]
        private static partial int createFramebufferNative();

        public static int GenFramebuffer() => createFramebufferNative();

        [JSImport("deleteFramebuffer", module)]
        private static partial void deleteFramebufferNative(int framebuffer);

        public static void DeleteFramebuffer(int framebuffer)
        {
            Flush();
            if (boundFramebuffer == framebuffer) boundFramebuffer = 0;
            deleteFramebufferNative(framebuffer);
        }

        public static void BindFramebuffer(FramebufferTarget target, int framebuffer)
        {
            int t = (int)target;
            if (t == GL_FRAMEBUFFER)
            {
                if (boundFramebuffer == framebuffer) return;
                boundFramebuffer = framebuffer;
            }
            else
            {
                boundFramebuffer = -1;
            }

            ensureCmd(3);
            int p = cmdPos;
            cmdPtr[p] = OP_BIND_FRAMEBUFFER;
            cmdPtr[p + 1] = t;
            cmdPtr[p + 2] = framebuffer;
            cmdPos = p + 3;
        }

        public static void FramebufferTexture2D(FramebufferTarget target, FramebufferAttachment attachment, TextureTarget2d textureTarget, int texture, int level)
        {
            ensureCmd(6);
            int p = cmdPos;
            cmdPtr[p] = OP_FB_TEXTURE_2D;
            cmdPtr[p + 1] = (int)target;
            cmdPtr[p + 2] = (int)attachment;
            cmdPtr[p + 3] = (int)textureTarget;
            cmdPtr[p + 4] = texture;
            cmdPtr[p + 5] = level;
            cmdPos = p + 6;
        }

        public static void InvalidateFramebuffer(FramebufferTarget target, int count, ref FramebufferAttachment attachment)
        {
            ensureCmd(3);
            int p = cmdPos;
            cmdPtr[p] = OP_INVALIDATE_FB;
            cmdPtr[p + 1] = (int)target;
            cmdPtr[p + 2] = (int)attachment;
            cmdPos = p + 3;
        }

        [JSImport("createRenderbuffer", module)]
        private static partial int createRenderbufferNative();

        public static int GenRenderbuffer() => createRenderbufferNative();

        [JSImport("deleteRenderbuffer", module)]
        private static partial void deleteRenderbufferNative(int renderbuffer);

        public static void DeleteRenderbuffer(int renderbuffer)
        {
            Flush();
            if (boundRenderbuffer == renderbuffer) boundRenderbuffer = 0;
            deleteRenderbufferNative(renderbuffer);
        }

        public static void BindRenderbuffer(RenderbufferTarget target, int renderbuffer)
        {
            int t = (int)target;
            if (t == GL_RENDERBUFFER)
            {
                if (boundRenderbuffer == renderbuffer) return;
                boundRenderbuffer = renderbuffer;
            }

            ensureCmd(3);
            int p = cmdPos;
            cmdPtr[p] = OP_BIND_RENDERBUFFER;
            cmdPtr[p + 1] = t;
            cmdPtr[p + 2] = renderbuffer;
            cmdPos = p + 3;
        }

        public static void RenderbufferStorage(RenderbufferTarget target, RenderbufferInternalFormat format, int width, int height)
        {
            ensureCmd(5);
            int p = cmdPos;
            cmdPtr[p] = OP_RB_STORAGE;
            cmdPtr[p + 1] = (int)target;
            cmdPtr[p + 2] = (int)format;
            cmdPtr[p + 3] = width;
            cmdPtr[p + 4] = height;
            cmdPos = p + 5;
        }

        public static void FramebufferRenderbuffer(FramebufferTarget target, FramebufferAttachment attachment, RenderbufferTarget renderbufferTarget, int renderbuffer)
        {
            ensureCmd(5);
            int p = cmdPos;
            cmdPtr[p] = OP_FB_RENDERBUFFER;
            cmdPtr[p + 1] = (int)target;
            cmdPtr[p + 2] = (int)attachment;
            cmdPtr[p + 3] = (int)renderbufferTarget;
            cmdPtr[p + 4] = renderbuffer;
            cmdPos = p + 5;
        }

        #endregion

        #region Shaders

        [JSImport("createShader", module)]
        private static partial int createShader(int type);

        public static int CreateShader(ShaderType type) => createShader((int)type);

        [JSImport("deleteShader", module)]
        private static partial void deleteShaderNative(int shader);

        public static void DeleteShader(int shader)
        {
            Flush();
            deleteShaderNative(shader);
        }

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
        private static partial void deleteProgramNative(int program);

        public static void DeleteProgram(int program)
        {
            Flush();
            if (currentProgram == program) currentProgram = 0;

            if (uniformBlockBindings.Count > 0)
            {
                List<long>? toRemove = null;
                foreach (long k in uniformBlockBindings.Keys)
                {
                    if ((int)(k >> 32) == program)
                        (toRemove ??= new List<long>()).Add(k);
                }

                if (toRemove != null)
                {
                    foreach (long k in toRemove)
                        uniformBlockBindings.Remove(k);
                }
            }

            deleteProgramNative(program);
        }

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

        public static void UseProgram(int program)
        {
            if (currentProgram == program)
                return;

            currentProgram = program;

            ensureCmd(2);
            int p = cmdPos;
            cmdPtr[p] = OP_USE_PROGRAM;
            cmdPtr[p + 1] = program;
            cmdPos = p + 2;
        }

        [JSImport("getUniformLocation", module)]
        public static partial int GetUniformLocation(int program, string name);

        [JSImport("getUniformBlockIndex", module)]
        public static partial int GetUniformBlockIndex(int program, string name);

        public static void UniformBlockBinding(int program, int index, int binding)
        {
            long key = ((long)program << 32) | (uint)index;
            if (uniformBlockBindings.TryGetValue(key, out int existing) && existing == binding)
                return;

            uniformBlockBindings[key] = binding;

            ensureCmd(4);
            int p = cmdPos;
            cmdPtr[p] = OP_UNIFORM_BLOCK_BIND;
            cmdPtr[p + 1] = program;
            cmdPtr[p + 2] = index;
            cmdPtr[p + 3] = binding;
            cmdPos = p + 4;
        }

        public static void Uniform1(int location, int value)
        {
            if (location < 0) return;
            ensureCmd(3);
            int p = cmdPos;
            cmdPtr[p] = OP_UNIFORM_1I;
            cmdPtr[p + 1] = location;
            cmdPtr[p + 2] = value;
            cmdPos = p + 3;
        }

        public static void Uniform1(int location, float value)
        {
            if (location < 0) return;
            ensureCmd(3);
            int p = cmdPos;
            cmdPtr[p] = OP_UNIFORM_1F;
            cmdPtr[p + 1] = location;
            cmdPtr[p + 2] = BitConverter.SingleToInt32Bits(value);
            cmdPos = p + 3;
        }

        public static void Uniform2(int location, ref Vector2 value)
        {
            if (location < 0) return;
            ensureCmd(4);
            int p = cmdPos;
            cmdPtr[p] = OP_UNIFORM_2F;
            cmdPtr[p + 1] = location;
            cmdPtr[p + 2] = BitConverter.SingleToInt32Bits(value.X);
            cmdPtr[p + 3] = BitConverter.SingleToInt32Bits(value.Y);
            cmdPos = p + 4;
        }

        public static void Uniform3(int location, ref Vector3 value)
        {
            if (location < 0) return;
            ensureCmd(5);
            int p = cmdPos;
            cmdPtr[p] = OP_UNIFORM_3F;
            cmdPtr[p + 1] = location;
            cmdPtr[p + 2] = BitConverter.SingleToInt32Bits(value.X);
            cmdPtr[p + 3] = BitConverter.SingleToInt32Bits(value.Y);
            cmdPtr[p + 4] = BitConverter.SingleToInt32Bits(value.Z);
            cmdPos = p + 5;
        }

        public static void Uniform4(int location, ref Vector4 value)
        {
            if (location < 0) return;
            ensureCmd(6);
            int p = cmdPos;
            cmdPtr[p] = OP_UNIFORM_4F;
            cmdPtr[p + 1] = location;
            cmdPtr[p + 2] = BitConverter.SingleToInt32Bits(value.X);
            cmdPtr[p + 3] = BitConverter.SingleToInt32Bits(value.Y);
            cmdPtr[p + 4] = BitConverter.SingleToInt32Bits(value.Z);
            cmdPtr[p + 5] = BitConverter.SingleToInt32Bits(value.W);
            cmdPos = p + 6;
        }

        public static void UniformMatrix2(int location, bool transpose, ref Matrix2 matrix)
        {
            if (location < 0) return;
            fixed (Matrix2* pointer = &matrix)
                emitUniformMatrix(location, 2, transpose, pointer, 16);
        }

        public static void UniformMatrix3(int location, bool transpose, ref Matrix3 matrix)
        {
            if (location < 0) return;
            fixed (Matrix3* pointer = &matrix)
                emitUniformMatrix(location, 3, transpose, pointer, 36);
        }

        public static void UniformMatrix4(int location, bool transpose, ref Matrix4 matrix)
        {
            if (location < 0) return;
            fixed (Matrix4* pointer = &matrix)
                emitUniformMatrix(location, 4, transpose, pointer, 64);
        }

        private static void emitUniformMatrix(int location, int size, bool transpose, void* ptr, int byteLength)
        {
            ensureCmd(5);
            int off = stageData(ptr, byteLength);
            int p = cmdPos;
            cmdPtr[p] = OP_UNIFORM_MATRIX;
            cmdPtr[p + 1] = location;
            cmdPtr[p + 2] = size;
            cmdPtr[p + 3] = transpose ? 1 : 0;
            cmdPtr[p + 4] = off;
            cmdPos = p + 5;
        }

        #endregion
    }
}
