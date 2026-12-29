// WebGL2 answers for the GL calls of the framework's OpenGL renderer (see Framework/Browser/WebGL.cs).
// Objects are handed to managed code as small integers; 0 is GL's "none".
// Void draw/state commands arrive batched via flush(cmdPtr, cmdLen, dataPtr) once per frame.
export function createGL(canvas, heap) {
    const gl = canvas.getContext('webgl2', {
        alpha: false,
        antialias: false,
        depth: true,
        stencil: true,
        premultipliedAlpha: false,
        preserveDrawingBuffer: false,
        powerPreference: 'high-performance',
        // Never desynchronized: Chrome then also shows frames that are still being drawn, which flickers.
    });
    if (!gl) throw new Error('This browser does not support WebGL 2.');

    const objects = [null];
    const free = [];
    const add = object => {
        const id = free.length ? free.pop() : objects.length;
        objects[id] = object;
        return id;
    };
    const get = id => id === 0 ? null : objects[id];
    const remove = id => {
        if (id === 0) return null;
        const object = objects[id];
        objects[id] = undefined;
        free.push(id);
        return object;
    };

    const locations = [null];
    const invAttach = [0];

    let u8 = heap();
    let i32 = new Int32Array(u8.buffer);
    let f32 = new Float32Array(u8.buffer);
    const refreshHeap = () => {
        // WebAssembly.Memory.grow() detaches the previous ArrayBuffer (byteLength becomes 0).
        if (u8.buffer.byteLength === 0) {
            u8 = heap();
            i32 = new Int32Array(u8.buffer);
            f32 = new Float32Array(u8.buffer);
        }
    };

    const extensions = gl.getSupportedExtensions() || [];
    for (const name of ['EXT_color_buffer_float', 'OES_texture_float_linear', 'EXT_texture_filter_anisotropic'])
        if (extensions.includes(name)) gl.getExtension(name);

    // Detect software rasterizers (SwiftShader / llvmpipe / Basic Render Driver) so the host can
    // avoid multiplying pixel fill rate on HiDPI displays.
    let software = false;
    try {
        const dbg = gl.getExtension('WEBGL_debug_renderer_info');
        const renderer = String((dbg ? gl.getParameter(dbg.UNMASKED_RENDERER_WEBGL) : gl.getParameter(gl.RENDERER)) ?? '');
        software = /swiftshader|llvmpipe|software|basic render driver|lavapipe/i.test(renderer);
    } catch { }

    const api = {
        // Executes a flat command buffer written by WebGL.cs in a single WASM->JS call.
        flush(cmdPtr, cmdLen, dataPtr) {
            refreshHeap();
            const cmd = i32;
            const flt = f32;
            const mem = u8;
            const dataBase = dataPtr >>> 0;
            let i = (cmdPtr >>> 0) >>> 2;
            const end = i + cmdLen;

            while (i < end) {
                switch (cmd[i++]) {
                    case 1: // ENABLE
                        gl.enable(cmd[i++]);
                        break;
                    case 2: // DISABLE
                        gl.disable(cmd[i++]);
                        break;
                    case 3: // HINT
                        gl.hint(cmd[i++], cmd[i++]);
                        break;
                    case 4: // VIEWPORT
                        gl.viewport(cmd[i++], cmd[i++], cmd[i++], cmd[i++]);
                        break;
                    case 5: // SCISSOR
                        gl.scissor(cmd[i++], cmd[i++], cmd[i++], cmd[i++]);
                        break;
                    case 6: // CLEAR
                        gl.clear(cmd[i++]);
                        break;
                    case 7: // CLEAR_COLOR
                        gl.clearColor(flt[i], flt[i + 1], flt[i + 2], flt[i + 3]);
                        i += 4;
                        break;
                    case 8: // CLEAR_DEPTH
                        gl.clearDepth(flt[i++]);
                        break;
                    case 9: // CLEAR_STENCIL
                        gl.clearStencil(cmd[i++]);
                        break;
                    case 10: { // COLOR_MASK
                        const m = cmd[i++];
                        gl.colorMask((m & 1) !== 0, (m & 2) !== 0, (m & 4) !== 0, (m & 8) !== 0);
                        break;
                    }
                    case 11: // DEPTH_MASK
                        gl.depthMask(cmd[i++] !== 0);
                        break;
                    case 12: // DEPTH_FUNC
                        gl.depthFunc(cmd[i++]);
                        break;
                    case 13: // STENCIL_FUNC
                        gl.stencilFunc(cmd[i++], cmd[i++], cmd[i++]);
                        break;
                    case 14: // STENCIL_OP
                        gl.stencilOp(cmd[i++], cmd[i++], cmd[i++]);
                        break;
                    case 15: // BLEND_EQ_SEP
                        gl.blendEquationSeparate(cmd[i++], cmd[i++]);
                        break;
                    case 16: // BLEND_FUNC_SEP
                        gl.blendFuncSeparate(cmd[i++], cmd[i++], cmd[i++], cmd[i++]);
                        break;
                    case 17: // PIXEL_STORE
                        gl.pixelStorei(cmd[i++], cmd[i++]);
                        break;
                    case 18: { // BIND_BUFFER
                        const target = cmd[i++], id = cmd[i++];
                        gl.bindBuffer(target, id === 0 ? null : objects[id]);
                        break;
                    }
                    case 19: { // BIND_BUFFER_BASE
                        const target = cmd[i++], index = cmd[i++], id = cmd[i++];
                        gl.bindBufferBase(target, index, id === 0 ? null : objects[id]);
                        break;
                    }
                    case 20: // BUFFER_DATA_ZERO
                        gl.bufferData(cmd[i++], cmd[i++], cmd[i++]);
                        break;
                    case 21: { // BUFFER_DATA_INLINE
                        const target = cmd[i++], size = cmd[i++], off = cmd[i++], usage = cmd[i++];
                        gl.bufferData(target, mem, usage, dataBase + off, size);
                        break;
                    }
                    case 22: { // BUFFER_SUB_INLINE
                        const target = cmd[i++], offset = cmd[i++], size = cmd[i++], off = cmd[i++];
                        gl.bufferSubData(target, offset, mem, dataBase + off, size);
                        break;
                    }
                    case 23: { // BIND_VAO
                        const id = cmd[i++];
                        gl.bindVertexArray(id === 0 ? null : objects[id]);
                        break;
                    }
                    case 24: // ENABLE_ATTRIB
                        gl.enableVertexAttribArray(cmd[i++]);
                        break;
                    case 25: // VERTEX_ATTRIB_PTR
                        gl.vertexAttribPointer(cmd[i++], cmd[i++], cmd[i++], cmd[i++] !== 0, cmd[i++], cmd[i++]);
                        break;
                    case 26: // VERTEX_ATTRIB_IPTR
                        gl.vertexAttribIPointer(cmd[i++], cmd[i++], cmd[i++], cmd[i++], cmd[i++]);
                        break;
                    case 27: // DRAW_ELEMENTS
                        gl.drawElements(cmd[i++], cmd[i++], cmd[i++], cmd[i++]);
                        break;
                    case 28: // ACTIVE_TEXTURE
                        gl.activeTexture(cmd[i++]);
                        break;
                    case 29: { // BIND_TEXTURE
                        const target = cmd[i++], id = cmd[i++];
                        gl.bindTexture(target, id === 0 ? null : objects[id]);
                        break;
                    }
                    case 30: { // TEX_PARAM_I
                        const target = cmd[i++], name = cmd[i++], value = cmd[i++];
                        if (name === 0x813A || name === 0x813B) gl.texParameterf(target, name, value);
                        else if (name === 0x2800 && value !== 0x2600 && value !== 0x2601) break;
                        else gl.texParameteri(target, name, value);
                        break;
                    }
                    case 31: // GENERATE_MIPMAP
                        gl.generateMipmap(cmd[i++]);
                        break;
                    case 32: { // BIND_FRAMEBUFFER
                        const target = cmd[i++], id = cmd[i++];
                        gl.bindFramebuffer(target, id === 0 ? null : objects[id]);
                        break;
                    }
                    case 33: { // FB_TEXTURE_2D
                        const target = cmd[i++], attach = cmd[i++], texTarget = cmd[i++], id = cmd[i++], level = cmd[i++];
                        gl.framebufferTexture2D(target, attach, texTarget, id === 0 ? null : objects[id], level);
                        break;
                    }
                    case 34: { // INVALIDATE_FB
                        const target = cmd[i++];
                        invAttach[0] = cmd[i++];
                        gl.invalidateFramebuffer(target, invAttach);
                        break;
                    }
                    case 35: { // BIND_RENDERBUFFER
                        const target = cmd[i++], id = cmd[i++];
                        gl.bindRenderbuffer(target, id === 0 ? null : objects[id]);
                        break;
                    }
                    case 36: // RB_STORAGE
                        gl.renderbufferStorage(cmd[i++], cmd[i++], cmd[i++], cmd[i++]);
                        break;
                    case 37: { // FB_RENDERBUFFER
                        const target = cmd[i++], attach = cmd[i++], rbTarget = cmd[i++], id = cmd[i++];
                        gl.framebufferRenderbuffer(target, attach, rbTarget, id === 0 ? null : objects[id]);
                        break;
                    }
                    case 38: { // USE_PROGRAM
                        const id = cmd[i++];
                        gl.useProgram(id === 0 ? null : objects[id]);
                        break;
                    }
                    case 39: { // UNIFORM_BLOCK_BIND
                        const prog = cmd[i++], idx = cmd[i++], binding = cmd[i++];
                        gl.uniformBlockBinding(objects[prog], idx, binding);
                        break;
                    }
                    case 40: // UNIFORM_1I
                        gl.uniform1i(locations[cmd[i++]], cmd[i++]);
                        break;
                    case 41: // UNIFORM_1F
                        gl.uniform1f(locations[cmd[i++]], flt[i++]);
                        break;
                    case 42: { // UNIFORM_2F
                        const loc = locations[cmd[i++]];
                        gl.uniform2f(loc, flt[i], flt[i + 1]);
                        i += 2;
                        break;
                    }
                    case 43: { // UNIFORM_3F
                        const loc = locations[cmd[i++]];
                        gl.uniform3f(loc, flt[i], flt[i + 1], flt[i + 2]);
                        i += 3;
                        break;
                    }
                    case 44: { // UNIFORM_4F
                        const loc = locations[cmd[i++]];
                        gl.uniform4f(loc, flt[i], flt[i + 1], flt[i + 2], flt[i + 3]);
                        i += 4;
                        break;
                    }
                    case 45: { // UNIFORM_MATRIX
                        const loc = locations[cmd[i++]], size = cmd[i++], transpose = cmd[i++] !== 0, off = cmd[i++];
                        const floatOff = (dataBase + off) >>> 2;
                        if (size === 2) gl.uniformMatrix2fv(loc, transpose, flt, floatOff, 4);
                        else if (size === 3) gl.uniformMatrix3fv(loc, transpose, flt, floatOff, 9);
                        else gl.uniformMatrix4fv(loc, transpose, flt, floatOff, 16);
                        break;
                    }
                }
            }
        },

        finish: () => gl.finish(),

        getString: name => {
            const value = String(gl.getParameter(name) ?? '');
            // The renderer recognises GLES by this prefix and then cross-compiles shaders to ESSL.
            return name === gl.VERSION ? `OpenGL ES 3.0 (${value})` : value;
        },
        getExtension: index => 'GL_' + (extensions[index] ?? ''),
        getInteger: name => name === 0x821D ? extensions.length : Number(gl.getParameter(name)) | 0,

        createBuffer: () => add(gl.createBuffer()),
        deleteBuffer: id => gl.deleteBuffer(remove(id)),
        bufferData: (target, size, pointer, usage) => {
            refreshHeap();
            if (pointer === 0) gl.bufferData(target, size, usage);
            else gl.bufferData(target, u8, usage, pointer >>> 0, size);
        },
        bufferSubData: (target, offset, size, pointer) => {
            refreshHeap();
            gl.bufferSubData(target, offset, u8, pointer >>> 0, size);
        },

        createVertexArray: () => add(gl.createVertexArray()),
        deleteVertexArray: id => gl.deleteVertexArray(remove(id)),

        createTexture: () => add(gl.createTexture()),
        deleteTexture: id => gl.deleteTexture(remove(id)),
        texImage2D: (target, level, internalFormat, width, height, format, type, pointer) => {
            if (pointer === 0) gl.texImage2D(target, level, internalFormat, width, height, 0, format, type, null);
            else {
                refreshHeap();
                gl.texImage2D(target, level, internalFormat, width, height, 0, format, type, u8, pointer >>> 0);
            }
        },
        texSubImage2D: (target, level, x, y, width, height, format, type, pointer) => {
            refreshHeap();
            gl.texSubImage2D(target, level, x, y, width, height, format, type, u8, pointer >>> 0);
        },
        readPixels: (x, y, width, height, format, type, pointer) => {
            refreshHeap();
            gl.readPixels(x, y, width, height, format, type, u8, pointer >>> 0);
        },

        createFramebuffer: () => add(gl.createFramebuffer()),
        deleteFramebuffer: id => gl.deleteFramebuffer(remove(id)),
        createRenderbuffer: () => add(gl.createRenderbuffer()),
        deleteRenderbuffer: id => gl.deleteRenderbuffer(remove(id)),

        createShader: type => add(gl.createShader(type)),
        deleteShader: id => gl.deleteShader(remove(id)),
        shaderSource: (id, source) => gl.shaderSource(get(id), source),
        compileShader: id => gl.compileShader(get(id)),
        getShaderParameter: (id, name) => Number(gl.getShaderParameter(get(id), name)),
        getShaderInfoLog: id => gl.getShaderInfoLog(get(id)) ?? '',
        createProgram: () => add(gl.createProgram()),
        deleteProgram: id => gl.deleteProgram(remove(id)),
        attachShader: (program, shader) => gl.attachShader(get(program), get(shader)),
        detachShader: (program, shader) => gl.detachShader(get(program), get(shader)),
        linkProgram: id => gl.linkProgram(get(id)),
        getProgramParameter: (id, name) => Number(gl.getProgramParameter(get(id), name)),
        getProgramInfoLog: id => gl.getProgramInfoLog(get(id)) ?? '',
        getUniformLocation: (program, name) => {
            const location = gl.getUniformLocation(get(program), name);
            if (location === null) return -1;
            locations.push(location);
            return locations.length - 1;
        },
        getUniformBlockIndex: (program, name) => gl.getUniformBlockIndex(get(program), name),
    };

    return { gl, api, software };
}

// The browser takes the graphics away when the driver restarts, or as some computers wake up, and all that the game had
// put there is gone with them: it stops with an error at the next shader it prepares. Loading the page again brings the
// game back. Never twice within two minutes, or a driver that keeps failing would keep the page loading.
export function reloadWhenLost(canvas, { storage = () => sessionStorage, now = Date.now, page = document, reload = () => location.reload() } = {}) {
    const key = 'typebeat-graphics-lost';
    canvas.addEventListener('webglcontextlost', () => {
        try {
            const last = Number(storage().getItem(key));
            if (now() - last < 120000) return;
            storage().setItem(key, now());
        } catch { return; } // nowhere to remember the last time
        if (page.visibilityState !== 'hidden') return reload();
        page.addEventListener('visibilitychange', reload, { once: true });
    });
}
