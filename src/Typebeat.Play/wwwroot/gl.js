// WebGL2 answers for the GL calls of the framework's OpenGL renderer (see Framework/Browser/WebGL.cs).
// Objects are handed to managed code as small integers; 0 is GL's "none".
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

    // Uniform locations belong to a program; they are numbered per program and looked up through it.
    const locations = [null];
    let currentProgram = 0;

    let u8 = heap(), f32 = new Float32Array(u8.buffer);
    const bytes = () => {
        if (u8.buffer.byteLength === 0 || u8.buffer !== heap().buffer) {
            u8 = heap();
            f32 = new Float32Array(u8.buffer);
        }
        return u8;
    };
    const floats = () => (bytes(), f32);

    const extensions = gl.getSupportedExtensions() || [];
    for (const name of ['EXT_color_buffer_float', 'OES_texture_float_linear', 'EXT_texture_filter_anisotropic'])
        if (extensions.includes(name)) gl.getExtension(name);

    const api = {
        enable: cap => gl.enable(cap),
        disable: cap => gl.disable(cap),
        hint: (target, mode) => gl.hint(target, mode),
        finish: () => gl.finish(),
        viewport: (x, y, w, h) => gl.viewport(x, y, w, h),
        scissor: (x, y, w, h) => gl.scissor(x, y, w, h),
        clear: mask => gl.clear(mask),
        clearColor: (r, g, b, a) => gl.clearColor(r, g, b, a),
        clearDepth: d => gl.clearDepth(d),
        clearStencil: s => gl.clearStencil(s),
        colorMask: (r, g, b, a) => gl.colorMask(r, g, b, a),
        depthMask: flag => gl.depthMask(flag),
        depthFunc: func => gl.depthFunc(func),
        stencilFunc: (func, ref, mask) => gl.stencilFunc(func, ref, mask),
        stencilOp: (fail, zfail, zpass) => gl.stencilOp(fail, zfail, zpass),
        blendEquationSeparate: (rgb, alpha) => gl.blendEquationSeparate(rgb, alpha),
        blendFuncSeparate: (sr, dr, sa, da) => gl.blendFuncSeparate(sr, dr, sa, da),
        pixelStore: (name, value) => gl.pixelStorei(name, value),

        getString: name => {
            const value = String(gl.getParameter(name) ?? '');
            // The renderer recognises GLES by this prefix and then cross-compiles shaders to ESSL.
            return name === gl.VERSION ? `OpenGL ES 3.0 (${value})` : value;
        },
        getExtension: index => 'GL_' + (extensions[index] ?? ''),
        getInteger: name => name === 0x821D ? extensions.length : Number(gl.getParameter(name)) | 0,

        createBuffer: () => add(gl.createBuffer()),
        deleteBuffer: id => gl.deleteBuffer(remove(id)),
        bindBuffer: (target, id) => gl.bindBuffer(target, get(id)),
        bindBufferBase: (target, index, id) => gl.bindBufferBase(target, index, get(id)),
        bufferData: (target, size, pointer, usage) => {
            if (pointer === 0) gl.bufferData(target, size, usage);
            else gl.bufferData(target, bytes(), usage, pointer >>> 0, size);
        },
        bufferSubData: (target, offset, size, pointer) => gl.bufferSubData(target, offset, bytes(), pointer >>> 0, size),

        createVertexArray: () => add(gl.createVertexArray()),
        deleteVertexArray: id => gl.deleteVertexArray(remove(id)),
        bindVertexArray: id => gl.bindVertexArray(get(id)),
        enableVertexAttribArray: index => gl.enableVertexAttribArray(index),
        vertexAttribPointer: (index, size, type, normalized, stride, offset) => gl.vertexAttribPointer(index, size, type, normalized, stride, offset),
        vertexAttribIPointer: (index, size, type, stride, offset) => gl.vertexAttribIPointer(index, size, type, stride, offset),
        drawElements: (mode, count, type, offset) => gl.drawElements(mode, count, type, offset),

        createTexture: () => add(gl.createTexture()),
        deleteTexture: id => gl.deleteTexture(remove(id)),
        activeTexture: unit => gl.activeTexture(unit),
        bindTexture: (target, id) => gl.bindTexture(target, get(id)),
        texParameteri: (target, name, value) => {
            // Level-of-detail limits are float parameters in WebGL.
            if (name === 0x813A || name === 0x813B) gl.texParameterf(target, name, value);
            // The framework sets the magnification filter to its own enum's value (0 or 1), which
            // desktop GL rejects and leaves at the default; do the same without the console warning.
            else if (name === 0x2800 && value !== 0x2600 && value !== 0x2601) return;
            else gl.texParameteri(target, name, value);
        },
        texImage2D: (target, level, internalFormat, width, height, format, type, pointer) => {
            if (pointer === 0) gl.texImage2D(target, level, internalFormat, width, height, 0, format, type, null);
            else gl.texImage2D(target, level, internalFormat, width, height, 0, format, type, bytes(), pointer >>> 0);
        },
        texSubImage2D: (target, level, x, y, width, height, format, type, pointer) =>
            gl.texSubImage2D(target, level, x, y, width, height, format, type, bytes(), pointer >>> 0),
        generateMipmap: target => gl.generateMipmap(target),
        readPixels: (x, y, width, height, format, type, pointer) => gl.readPixels(x, y, width, height, format, type, bytes(), pointer >>> 0),

        createFramebuffer: () => add(gl.createFramebuffer()),
        deleteFramebuffer: id => gl.deleteFramebuffer(remove(id)),
        bindFramebuffer: (target, id) => gl.bindFramebuffer(target, get(id)),
        framebufferTexture2D: (target, attachment, textureTarget, id, level) => gl.framebufferTexture2D(target, attachment, textureTarget, get(id), level),
        invalidateFramebuffer: (target, attachment) => gl.invalidateFramebuffer(target, [attachment]),
        createRenderbuffer: () => add(gl.createRenderbuffer()),
        deleteRenderbuffer: id => gl.deleteRenderbuffer(remove(id)),
        bindRenderbuffer: (target, id) => gl.bindRenderbuffer(target, get(id)),
        renderbufferStorage: (target, format, width, height) => gl.renderbufferStorage(target, format, width, height),
        framebufferRenderbuffer: (target, attachment, renderbufferTarget, id) => gl.framebufferRenderbuffer(target, attachment, renderbufferTarget, get(id)),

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
        useProgram: id => {
            currentProgram = id;
            gl.useProgram(get(id));
        },
        getUniformLocation: (program, name) => {
            const location = gl.getUniformLocation(get(program), name);
            if (location === null) return -1;
            locations.push(location);
            return locations.length - 1;
        },
        getUniformBlockIndex: (program, name) => gl.getUniformBlockIndex(get(program), name),
        uniformBlockBinding: (program, index, binding) => gl.uniformBlockBinding(get(program), index, binding),
        uniform1i: (location, value) => location >= 0 && gl.uniform1i(locations[location], value),
        uniform1f: (location, value) => location >= 0 && gl.uniform1f(locations[location], value),
        uniform2f: (location, x, y) => location >= 0 && gl.uniform2f(locations[location], x, y),
        uniform3f: (location, x, y, z) => location >= 0 && gl.uniform3f(locations[location], x, y, z),
        uniform4f: (location, x, y, z, w) => location >= 0 && gl.uniform4f(locations[location], x, y, z, w),
        uniformMatrix: (location, size, transpose, pointer) => {
            if (location < 0) return;
            const data = floats(), offset = (pointer >>> 0) / 4, count = size * size;
            if (size === 2) gl.uniformMatrix2fv(locations[location], transpose, data, offset, count);
            else if (size === 3) gl.uniformMatrix3fv(locations[location], transpose, data, offset, count);
            else gl.uniformMatrix4fv(locations[location], transpose, data, offset, count);
        },
    };

    return { gl, api };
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
