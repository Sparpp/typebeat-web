// The vertex layout is osu.Framework.Graphics.Rendering.Vertices.TexturedVertex2D.
const vertex = `#version 300 es
layout(location=0) in vec2 pos;
layout(location=1) in vec4 color;
layout(location=2) in vec2 uv;
layout(location=3) in vec4 rect;
layout(location=4) in vec2 feather;
uniform vec2 size;
out vec4 tint, bounds;
out vec2 coord, point, edge;
void main() {
    point = pos;
    gl_Position = vec4(pos / size * vec2(2.,-2.) + vec2(-1.,1.),0.,1.);
    tint = color;
    coord = uv;
    bounds = rect;
    edge = feather;
}`;
const fragment = `#version 300 es
precision highp float;
in vec4 tint, bounds;
in vec2 coord, point, edge;
uniform sampler2D tex;
uniform vec4 matrix, mask, effect, border;
uniform vec2 offset;
uniform float thickness;
out vec4 result;
void main() {
    vec2 p = mat2(matrix.xy,matrix.zw) * point + offset;
    float radius = min(effect.x, min(mask.z,mask.w)*.5);
    vec2 q = abs(p - mask.xy - mask.zw*.5) - mask.zw*.5 + radius;
    float d = length(max(q,0.)) + min(max(q.x,q.y),0.) - radius;
    float soft = max(effect.y,.001);
    float coverage = pow(clamp(-d/soft,0.,1.),max(.001,effect.z));
    if (effect.w > 0.) coverage *= smoothstep(-soft-1., -soft, d);
    vec2 over = max(bounds.xy-coord,coord-bounds.zw);
    vec2 fade = clamp(over/max(edge,vec2(.0000001)),0.,1.)*step(vec2(.0000001),edge);
    result = texture(tex,clamp(coord,bounds.xy,bounds.zw)) * tint;
    if (thickness > 0.) result = mix(result,border,smoothstep(-thickness-soft,-thickness,d));
    result.a *= coverage * (1.-fade.x) * (1.-fade.y);
}`;

export function graphics(canvas) {
    const gl = canvas.getContext('webgl2', {alpha:false, depth:false, antialias:true});
    if (!gl) throw Error('This browser needs WebGL 2 enabled to play.');
    const program = gl.createProgram();
    for (const [type,source] of [[gl.VERTEX_SHADER,vertex],[gl.FRAGMENT_SHADER,fragment]]) {
        const shader = gl.createShader(type);
        gl.shaderSource(shader,source);
        gl.compileShader(shader);
        if (!gl.getShaderParameter(shader,gl.COMPILE_STATUS)) throw Error(gl.getShaderInfoLog(shader));
        gl.attachShader(program,shader);
    }
    gl.linkProgram(program);
    if (!gl.getProgramParameter(program,gl.LINK_STATUS)) throw Error(gl.getProgramInfoLog(program));
    gl.useProgram(program);
    const loc = Object.fromEntries(['size','matrix','offset','mask','effect','border','thickness'].map(k=>[k,gl.getUniformLocation(program,k)]));
    gl.bindBuffer(gl.ARRAY_BUFFER,gl.createBuffer());
    let offset = 0;
    [2,4,2,4,2].forEach((components,i)=>{
        gl.enableVertexAttribArray(i);
        gl.vertexAttribPointer(i,components,gl.FLOAT,false,60,offset);
        offset += components * 4;
    });
    const indices = new Uint16Array(16384*6);
    for(let i=0,n=0;i<indices.length;i+=6,n+=4) indices.set([n,n+1,n+2,n,n+2,n+3],i);
    gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER,gl.createBuffer());
    gl.bufferData(gl.ELEMENT_ARRAY_BUFFER,indices,gl.STATIC_DRAW);
    gl.enable(gl.BLEND);
    const textures = new Map();
    const blend = [gl.ONE,gl.CONSTANT_ALPHA,gl.CONSTANT_COLOR,gl.DST_ALPHA,gl.DST_COLOR,gl.ONE,
        gl.ONE_MINUS_CONSTANT_ALPHA,gl.ONE_MINUS_CONSTANT_COLOR,gl.ONE_MINUS_DST_ALPHA,
        gl.ONE_MINUS_DST_COLOR,gl.ONE_MINUS_SRC_ALPHA,gl.ONE_MINUS_SRC_COLOR,gl.SRC_ALPHA,
        gl.SRC_ALPHA_SATURATE,gl.SRC_COLOR,gl.ZERO];
    const modes = [gl.POINTS,gl.LINES,gl.LINE_STRIP,gl.TRIANGLES,gl.TRIANGLE_STRIP];
    const stateBytes = new Uint8Array(30*4), s = new Float32Array(stateBytes.buffer);
    let scratch = new Uint8Array(65536);
    return {
        async image(id,bytes) {
            const bitmap = await createImageBitmap(new Blob([bytes]));
            const texture = gl.createTexture();
            gl.bindTexture(gl.TEXTURE_2D,texture);
            gl.texImage2D(gl.TEXTURE_2D,0,gl.RGBA,gl.RGBA,gl.UNSIGNED_BYTE,bitmap);
            gl.generateMipmap(gl.TEXTURE_2D);
            gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_MIN_FILTER,gl.LINEAR_MIPMAP_LINEAR);
            const size = [bitmap.width,bitmap.height];
            bitmap.close();
            if (textures.has(id)) gl.deleteTexture(textures.get(id));
            textures.set(id,texture);
            return size;
        },
        begin() {
            gl.disable(gl.SCISSOR_TEST);
            gl.viewport(0,0,canvas.width,canvas.height);
            gl.uniform2f(loc.size,canvas.width,canvas.height);
            gl.clearColor(.1,.1,.14,1);
            gl.clear(gl.COLOR_BUFFER_BIT);
            gl.enable(gl.SCISSOR_TEST);
        },
        upload(id,width,height,x,y,w,h,pixels) {
            if(!textures.has(id)) {
                const tex = gl.createTexture();
                textures.set(id,tex);
                gl.bindTexture(gl.TEXTURE_2D,tex);
                gl.texStorage2D(gl.TEXTURE_2D,1,gl.RGBA8,width,height);
                for (const key of [gl.TEXTURE_MIN_FILTER, gl.TEXTURE_MAG_FILTER]) gl.texParameteri(gl.TEXTURE_2D,key,gl.LINEAR);
                for (const key of [gl.TEXTURE_WRAP_S,gl.TEXTURE_WRAP_T]) gl.texParameteri(gl.TEXTURE_2D,key,gl.CLAMP_TO_EDGE);
            }
            gl.bindTexture(gl.TEXTURE_2D,textures.get(id));
            gl.texSubImage2D(gl.TEXTURE_2D,0,x,y,w,h,gl.RGBA,gl.UNSIGNED_BYTE,pixels.slice());
        },
        remove(id) { gl.deleteTexture(textures.get(id)); textures.delete(id); },
        render(id,mode,data,state) {
            state.copyTo(stateBytes);
            if (s[2]<=0 || s[3]<=0) return;
            gl.scissor(s[0],canvas.height-s[1]-s[3],s[2],s[3]);
            gl.uniform4fv(loc.matrix,s,4,4);
            gl.uniform2fv(loc.offset,s,8,2);
            gl.uniform4fv(loc.mask,s,10,4);
            gl.uniform4fv(loc.effect,s,14,4);
            gl.uniform1f(loc.thickness,s[18]);
            gl.uniform4fv(loc.border,s,19,4);
            gl.blendFuncSeparate(blend[s[23]],blend[s[24]],blend[s[25]],blend[s[26]]);
            gl.bindTexture(gl.TEXTURE_2D,textures.get(id) ?? null);
            if(scratch.length<data.length) scratch=new Uint8Array(data.length);
            data.copyTo(scratch);
            gl.bufferData(gl.ARRAY_BUFFER,scratch,gl.STREAM_DRAW,0,data.length);
            const count = data.length / 60;
            if(mode===-1) gl.drawElements(gl.TRIANGLES,count/4*6,gl.UNSIGNED_SHORT,0);
            else gl.drawArrays(modes[mode],0,count);
        }
    };
}
