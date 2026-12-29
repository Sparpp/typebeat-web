// .NET takes a socket's memory back when it cancels a receive or lets go of the socket, but its page side keeps the
// receive waiting, and writes the answer to that memory if a message or the close comes later. Something else lives there
// by then, which ended the whole game some time after a connection had closed slowly. So a receive that nobody waits for
// any more ends here, as it does when .NET aborts a socket.
const receives = Symbol.for('wasm ws_pending_receive_promise_queue');
const handle = Symbol.for('wasm cs_owned_js_handle'); // undefined once .NET has let go of the socket

globalThis.WebSocket = class extends WebSocket {
    #receives;

    get [receives]() { return this.#receives; }

    set [receives](queue) {
        const length = queue.getLength;
        // The runtime asks for the length before it takes a receive.
        queue.getLength = () => {
            while (length.call(queue) && (queue.peek().isDone || (handle in this && this[handle] === undefined)))
                queue.dequeue().reject(new Error('OperationCanceledException'));
            return length.call(queue);
        };
        this.#receives = queue;
    }
};
